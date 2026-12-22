import { useState, type ReactNode } from "react";
import { useAuth } from "../../auth/AuthProvider";
import {
  BLOCK_SOURCES, blockSourceLabel, actionLabel, isWallet, parseWallets,
  useBlocks, useActions, useSuspendAccount, useUnsuspendAccount, useBlockWallet,
  useUnblockWallet, useBulkBlock, useHoldVm, useReleaseVm, type BlockedWallet,
} from "./useCompliance";

// Admin enforcement: suspend an account, block a wallet, hold one VM, and the
// audit log. The server enforces the Admin role, requires reasons and writes the
// audit rows; this page only collects the input and says what will happen.

const muted = { color: "var(--text-secondary)", fontSize: "var(--text-sm)" } as const;
const row = { display: "flex", gap: 8, flexWrap: "wrap" } as const;
const when = (iso: string) => new Date(iso).toLocaleString();
const vms = (n: number) => `${n} VM${n === 1 ? "" : "s"}`;

/** A form card. Runs the action, then shows its result or error in place. */
function useRun() {
  const [msg, setMsg] = useState<{ ok: boolean; text: string } | null>(null);
  const [busy, setBusy] = useState(false);
  async function run(action: () => Promise<string>) {
    setBusy(true);
    setMsg(null);
    try { setMsg({ ok: true, text: await action() }); }
    catch (e) { setMsg({ ok: false, text: (e as { message?: string }).message || "Action failed." }); }
    finally { setBusy(false); }
  }
  const status = msg && (
    <p role={msg.ok ? "status" : "alert"} style={{ color: msg.ok ? "var(--success)" : "var(--danger)", fontSize: "var(--text-sm)" }}>{msg.text}</p>
  );
  return { busy, run, status };
}

function FormCard({ title, hint, children }: { title: string; hint: string; children: ReactNode }) {
  return (
    <section className="card" style={{ padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-3)" }}>
      <div>
        <h2 style={{ fontSize: "var(--text-md)" }}>{title}</h2>
        <p style={muted}>{hint}</p>
      </div>
      {children}
    </section>
  );
}

function Field({ label, value, onChange, placeholder }: { label: string; value: string; onChange: (v: string) => void; placeholder?: string }) {
  return (
    <label className="field">
      <span>{label}</span>
      <input type="text" value={value} placeholder={placeholder} onChange={(e) => onChange(e.target.value)} />
    </label>
  );
}

function SourceField({ value, onChange }: { value: number; onChange: (v: number) => void }) {
  return (
    <label className="field">
      <span>Source</span>
      <select value={value} onChange={(e) => onChange(Number(e.target.value))}>
        {BLOCK_SOURCES.map((s, i) => <option key={s} value={i}>{s}</option>)}
      </select>
    </label>
  );
}

function SuspendCard() {
  const { api } = useAuth();
  const suspend = useSuspendAccount(api);
  const unsuspend = useUnsuspendAccount(api);
  const { busy, run, status } = useRun();
  const [wallet, setWallet] = useState("");
  const [reason, setReason] = useState("");
  const v = { wallet: wallet.trim(), reason: reason.trim() };
  const ok = isWallet(wallet) && !busy;

  return (
    <FormCard title="Suspend an account" hint="Stops the wallet's VMs, takes its nodes out of scheduling and archives its templates. Funds are not touched.">
      <Field label="Wallet" value={wallet} onChange={setWallet} placeholder="0x…" />
      <Field label="Reason" value={reason} onChange={setReason} placeholder="For the audit log" />
      <div style={row}>
        <button className="btn-primary" disabled={!ok || !v.reason} onClick={() => {
          if (window.confirm(`Suspend ${v.wallet}? This stops its VMs, suspends its nodes and archives its templates.`))
            run(async () => `Suspended. ${vms((await suspend.mutateAsync(v)).affectedVms)} stopped.`);
        }}>Suspend</button>
        <button className="btn-ghost" disabled={!ok} onClick={() => run(async () => {
          await unsuspend.mutateAsync(v);
          return "Suspension lifted. VMs stay stopped and templates stay archived until the owner acts.";
        })}>Lift suspension</button>
      </div>
      {status}
    </FormCard>
  );
}

function BlockCard() {
  const { api } = useAuth();
  const block = useBlockWallet(api);
  const { busy, run, status } = useRun();
  const [wallet, setWallet] = useState("");
  const [source, setSource] = useState(0);
  const [reason, setReason] = useState("");
  const [reference, setReference] = useState("");

  return (
    <FormCard title="Block a wallet" hint="Works for wallets with no account too. Has the same effect as a suspension. Remove a block from the list below.">
      <Field label="Wallet" value={wallet} onChange={setWallet} placeholder="0x…" />
      <SourceField value={source} onChange={setSource} />
      <Field label="Reason" value={reason} onChange={setReason} />
      <Field label="Reference (optional)" value={reference} onChange={setReference} placeholder="Case number, SDN id" />
      <div style={row}>
        <button className="btn-primary" disabled={busy || !isWallet(wallet) || !reason.trim()} onClick={() => {
          if (window.confirm(`Block ${wallet.trim()}? This stops its VMs, suspends its nodes and archives its templates.`))
            run(async () => {
              await block.mutateAsync({ wallet: wallet.trim(), source, reason: reason.trim(), reference: reference.trim() || undefined });
              return "Wallet blocked.";
            });
        }}>Block</button>
      </div>
      {status}
    </FormCard>
  );
}

function HoldVmCard() {
  const { api } = useAuth();
  const hold = useHoldVm(api);
  const release = useReleaseVm(api);
  const { busy, run, status } = useRun();
  const [vmId, setVmId] = useState("");
  const [reason, setReason] = useState("");
  const [reference, setReference] = useState("");
  const id = vmId.trim();

  return (
    <FormCard title="Hold one VM" hint="Powers the VM off and stops the owner from starting or deleting it. The disk is kept.">
      <Field label="VM ID" value={vmId} onChange={setVmId} />
      <Field label="Reason" value={reason} onChange={setReason} />
      <Field label="Abuse report (optional)" value={reference} onChange={setReference} placeholder="ABU-2026-00001, needed for a hash check" />
      <div style={row}>
        <button className="btn-primary" disabled={busy || !id || !reason.trim()} onClick={() => {
          if (window.confirm(`Hold VM ${id}? It is powered off immediately.`))
            run(async () => {
              const r = await hold.mutateAsync({ vmId: id, reason: reason.trim(), reference: reference.trim() || undefined });
              return r.affectedVms ? "VM held and stopped." : "VM held. No stop was sent.";
            });
        }}>Hold VM</button>
        <button className="btn-ghost" disabled={busy || !id} onClick={() => run(async () => {
          await release.mutateAsync({ vmId: id, reason: reason.trim() });
          return "Hold lifted. The owner can start the VM again.";
        })}>Lift hold</button>
      </div>
      {status}
    </FormCard>
  );
}

function BulkCard() {
  const { api } = useAuth();
  const bulk = useBulkBlock(api);
  const { busy, run, status } = useRun();
  const [text, setText] = useState("");
  const [source, setSource] = useState(0);
  const [reason, setReason] = useState("");
  const { valid, invalid } = parseWallets(text);

  return (
    <FormCard title="Import a block list" hint="Adds many wallets at once. It does not stop VMs that are already running.">
      <label className="field">
        <span>Wallets, one per line</span>
        <textarea rows={4} value={text} placeholder="0x…" onChange={(e) => setText(e.target.value)} />
      </label>
      {invalid.length > 0 && (
        <p style={{ color: "var(--warning)", fontSize: "var(--text-sm)" }}>
          {invalid.length} not a valid address, will be left out: {invalid.slice(0, 3).join(", ")}{invalid.length > 3 ? "…" : ""}
        </p>
      )}
      <SourceField value={source} onChange={setSource} />
      <Field label="Reason" value={reason} onChange={setReason} />
      <div style={row}>
        <button className="btn-primary" disabled={busy || valid.length === 0 || !reason.trim()} onClick={() => {
          if (window.confirm(`Block ${valid.length} wallet${valid.length === 1 ? "" : "s"}?`))
            run(async () => {
              const n = await bulk.mutateAsync({ wallets: valid, source, reason: reason.trim() });
              setText("");
              return `Imported ${n}.`;
            });
        }}>Import {valid.length || ""}</button>
      </div>
      {status}
    </FormCard>
  );
}

export function AdminCompliancePage() {
  const { api } = useAuth();
  const [filter, setFilter] = useState("");
  // Only a complete address is sent: the server can't look up part of one.
  const wallet = isWallet(filter) ? filter.trim() : "";
  const blocks = useBlocks(api, wallet);
  const actions = useActions(api, wallet);
  const unblock = useUnblockWallet(api);
  const { busy, run, status } = useRun();

  function onUnblock(b: BlockedWallet) {
    const reason = window.prompt(`Remove the "${blockSourceLabel(b.source)}" block on ${b.walletAddress}? Reason:`);
    if (reason == null) return;
    run(async () => {
      await unblock.mutateAsync({ wallet: b.walletAddress, source: b.source, reason: reason.trim() });
      return "Block removed.";
    });
  }

  const item = { padding: "var(--space-3) 0", borderTop: "1px solid var(--border-subtle)", display: "flex", gap: "var(--space-2) var(--space-3)", flexWrap: "wrap", alignItems: "flex-start", justifyContent: "space-between" } as const;

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-5)" }}>
      <div>
        <h1 style={{ margin: 0 }}>Compliance</h1>
        <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>Withhold service from an account, a wallet or one VM. Every action is written to the audit log.</p>
      </div>

      <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(min(100%, 340px), 1fr))", gap: "var(--space-4)" }}>
        <SuspendCard />
        <BlockCard />
        <HoldVmCard />
        <BulkCard />
      </div>

      <div style={{ maxWidth: 460 }}>
        <Field label="Show one wallet only" value={filter} onChange={setFilter} placeholder="0x… (full address)" />
        {filter.trim() && !wallet && <p style={muted}>Enter the full address to filter.</p>}
      </div>

      <section>
        <h2 style={{ fontSize: "var(--text-md)", marginBottom: "var(--space-2)" }}>Blocked wallets</h2>
        {status}
        {blocks.isLoading && <p style={muted}>Loading…</p>}
        {blocks.isError && <p style={{ color: "var(--danger)" }}>Couldn't load the block list.</p>}
        {blocks.data?.length === 0 && <p style={muted}>No blocked wallets.</p>}
        {blocks.data?.map((b) => (
          <div key={b.id} style={item}>
            <div style={{ flex: "1 1 240px", minWidth: 0 }}>
              <div className="mono" style={{ fontSize: "var(--text-sm)" }}>{b.walletAddress}</div>
              <div>{b.reason}</div>
              <div style={muted}>
                {blockSourceLabel(b.source)}{b.reference ? ` · ${b.reference}` : ""} · {when(b.addedAt)} · by {b.addedBy}
              </div>
            </div>
            <button className="btn-ghost" style={{ fontSize: "var(--text-sm)" }} disabled={busy} onClick={() => onUnblock(b)}>Remove block</button>
          </div>
        ))}
      </section>

      <section>
        <h2 style={{ fontSize: "var(--text-md)", marginBottom: "var(--space-2)" }}>Audit log</h2>
        {actions.isLoading && <p style={muted}>Loading…</p>}
        {actions.isError && <p style={{ color: "var(--danger)" }}>Couldn't load the audit log.</p>}
        {actions.data?.length === 0 && <p style={muted}>No actions recorded.</p>}
        {actions.data?.map((a) => (
          <div key={a.id} style={item}>
            <div style={{ flex: "1 1 240px", minWidth: 0 }}>
              <div><strong>{actionLabel(a.type)}</strong>{a.reason ? `: ${a.reason}` : ""}</div>
              <div className="mono" style={{ fontSize: "var(--text-sm)" }}>
                {a.walletAddress}{a.metadata?.vmId ? ` · VM ${a.metadata.vmId}` : ""}
              </div>
              <div style={muted}>{a.reference ? `${a.reference} · ` : ""}{when(a.timestamp)} · by {a.actorWallet}</div>
            </div>
          </div>
        ))}
      </section>
    </div>
  );
}
