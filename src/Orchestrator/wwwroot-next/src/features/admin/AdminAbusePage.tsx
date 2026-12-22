import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import {
  actionLabel, categoryLabel, isWallet, reportedVmId, scanSummary,
  useAbuseQueue, useResolveReport, useHoldVm, useScanVm,
  type AbuseDecision, type AbuseQueueItem, type Tone,
} from "./useCompliance";

// Open abuse reports, most urgent first (the server sorts). Each is closed with
// one decision; a takedown runs the same suspension as the Compliance page. A
// report about a VM can also hold that VM under the report's reference, which is
// what the server requires before it will order a hash check.

const muted = { color: "var(--text-secondary)", fontSize: "var(--text-sm)" } as const;
const sm = { fontSize: "var(--text-sm)" } as const;
const when = (iso: string) => new Date(iso).toLocaleString();
const TONE: Record<Tone, string> = { ok: "var(--success)", warn: "var(--warning)", danger: "var(--danger)", neutral: "var(--text-secondary)" };
const priorityBadge = (p: string) => (p === "P0" ? "danger" : p === "P1" || p === "P2" ? "warn" : "neutral");

function ReportCard({ item, onDone }: { item: AbuseQueueItem; onDone: (text: string) => void }) {
  const { api } = useAuth();
  const { report: r, targetHistory } = item;
  const resolve = useResolveReport(api);
  const hold = useHoldVm(api);
  const scan = useScanVm(api);
  const [reason, setReason] = useState("");
  const [wallet, setWallet] = useState(r.targetWallet ?? "");
  const [note, setNote] = useState("");

  const vmId = reportedVmId(r.reportedResource);
  const why = reason.trim();
  const busy = resolve.isPending || hold.isPending || scan.isPending;
  const error = (resolve.error || hold.error || scan.error) as { message?: string } | null;

  // Clears the previous attempt's error so the card shows only the latest one.
  function start() { resolve.reset(); hold.reset(); scan.reset(); setNote(""); }

  function decide(action: AbuseDecision) {
    const target = wallet.trim();
    if (action === "takedown" && !window.confirm(`Take down ${target}? This suspends the account, stops its VMs, suspends its nodes and archives its templates.`)) return;
    start();
    resolve.mutate(
      { reference: r.reference, action, reason: why, targetWallet: action === "takedown" ? target : undefined },
      { onSuccess: (res) => onDone(action === "takedown" ? `${r.reference}: account suspended, ${res.affectedVms} VM(s) stopped.` : `${r.reference}: closed.`) },
    );
  }

  function holdVm(id: string) {
    if (!window.confirm(`Hold VM ${id}? It is powered off immediately and the owner can't start or delete it.`)) return;
    start();
    hold.mutate({ vmId: id, reason: why, reference: r.reference }, { onSuccess: () => setNote("VM held under this report.") });
  }

  function orderScan(id: string) {
    start();
    scan.mutate({ vmId: id, reason: why, reference: r.reference }, { onSuccess: () => setNote("Hash check ordered.") });
  }

  return (
    <article className="card" style={{ padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-3)" }}>
      <div>
        <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "baseline" }}>
          <span className={`badge ${priorityBadge(r.priority)}`}>{r.priority}</span>
          <h2 style={{ fontSize: "var(--text-md)" }}>{categoryLabel(r.category)}</h2>
          <span className="mono" style={muted}>{r.reference}</span>
        </div>
        <p style={muted}>Filed {when(r.createdAt)} · response target: {r.sla}</p>
      </div>

      <p style={{ whiteSpace: "pre-wrap" }}>{r.description}</p>

      <div style={{ ...muted, display: "flex", flexDirection: "column", gap: 2 }}>
        <span>Reported: <span className="mono">{r.reportedResource}</span></span>
        <span>Wallet: {r.targetWallet ? <span className="mono">{r.targetWallet}</span> : "not identified"}</span>
        {r.reporterContact && <span>Reporter: {r.reporterContact}</span>}
      </div>

      <details>
        <summary style={{ ...sm, cursor: "pointer" }}>Earlier actions against this wallet ({targetHistory.length})</summary>
        {targetHistory.map((a) => (
          <div key={a.id} style={{ ...muted, marginTop: 4 }}>
            {when(a.timestamp)} · {actionLabel(a.type)}{a.reason ? `: ${a.reason}` : ""}{a.reference ? ` (${a.reference})` : ""}
          </div>
        ))}
      </details>

      <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(min(100%, 260px), 1fr))", gap: "var(--space-3)" }}>
        <label className="field">
          <span>Reason (required for every action)</span>
          <input type="text" value={reason} onChange={(e) => setReason(e.target.value)} />
        </label>
        <label className="field">
          <span>Wallet to take down</span>
          <input type="text" className="mono" value={wallet} placeholder="0x…" onChange={(e) => setWallet(e.target.value)} />
        </label>
      </div>

      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        <button className="btn-ghost" style={sm} disabled={busy || !why} onClick={() => decide("dismiss")}>Dismiss</button>
        <button className="btn-ghost" style={sm} disabled={busy || !why} title="Closes the report and records a warning. Nobody is notified." onClick={() => decide("warn")}>Close with warning note</button>
        <button className="btn-ghost" style={{ ...sm, color: "var(--danger)" }} disabled={busy || !why || !isWallet(wallet)} onClick={() => decide("takedown")}>Take down account</button>
        {vmId && <button className="btn-ghost" style={sm} disabled={busy || !why} onClick={() => holdVm(vmId)}>Hold this VM</button>}
      </div>

      {r.category === "Csam" && (
        <div style={{ borderTop: "1px solid var(--border-subtle)", paddingTop: "var(--space-3)", display: "flex", flexDirection: "column", gap: 4 }}>
          <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center", justifyContent: "space-between" }}>
            <strong style={sm}>Hash check</strong>
            {vmId && <button className="btn-ghost" style={sm} disabled={busy || !why} onClick={() => orderScan(vmId)}>Run hash check</button>}
          </div>
          <span style={muted}>{vmId ? "Hold the VM first. The check only runs on a held VM." : "This report does not name a VM, so there is nothing to check."}</span>
          {r.scanRecords?.map((s) => {
            const { label, tone } = scanSummary(s);
            return (
              <span key={s.commandId} style={{ ...sm, color: TONE[tone] }}>
                {label} · {when(s.completedAt ?? s.orderedAt)}{s.matcher ? ` · ${s.matcher}` : ""}
              </span>
            );
          })}
        </div>
      )}

      {note && <p role="status" style={{ ...sm, color: "var(--success)" }}>{note}</p>}
      {error && <p role="alert" style={{ ...sm, color: "var(--danger)" }}>{error.message || "Action failed."}</p>}
    </article>
  );
}

export function AdminAbusePage() {
  const { api } = useAuth();
  const { data, isLoading, isError, refetch, isFetching } = useAbuseQueue(api);
  const [done, setDone] = useState("");

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 900 }}>
      <div style={{ display: "flex", flexWrap: "wrap", gap: "var(--space-3)", alignItems: "flex-end", justifyContent: "space-between" }}>
        <div>
          <h1 style={{ margin: 0 }}>Abuse reports</h1>
          <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>
            {data ? (data.length === 0 ? "No open reports." : `${data.length} open, most urgent first.`) : "Open reports, most urgent first."}
          </p>
        </div>
        <button className="btn-ghost" style={sm} disabled={isFetching} onClick={() => refetch()}>Refresh</button>
      </div>

      {done && <p role="status" style={{ color: "var(--success)" }}>{done}</p>}
      {isLoading && <p style={{ color: "var(--text-secondary)" }}>Loading…</p>}
      {isError && <p role="alert" style={{ color: "var(--danger)" }}>Couldn't load the reports.</p>}
      {data?.map((i) => <ReportCard key={i.report.id} item={i} onDone={setDone} />)}
    </div>
  );
}
