import { useState } from "react";
import { useParams, Link, useNavigate, Outlet } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { revealPassword } from "./walletPassword";
import { useVm, useVmAction, useDeleteVm, useVmMetrics, type CopyVersions, type VmDetail, type VmMetrics } from "./useVms";
import { allowedActions, normalizeStatus, unpaidStopTime, wasStoppedUnpaid, type BadgeTone, type VmAction } from "./vmStatus";
import { copySummary } from "./vmCopies";
import { CopyReadersNote, OpenCopies } from "./CopyLockCard";
import "./migration.css";
import { webAddresses } from "./webAddresses";
import { ActivityCard } from "./ActivityCard";
import { canMigrate, isSwitchingOver, vmBadge } from "./migration";
import { MigrationCard } from "./MigrationCard";
import { UpgradeCard } from "./UpgradeCard";
import { MoreNodesForVm, NewTermsOfNode } from "./VmTerms";
import { isAccepted } from "../nodes/nodeTerms";
import { SshAccess } from "../direct-access/SshAccess";
import { ExportCard } from "./ExportCard";
import { CheckCard } from "./CheckCard";
import { DeleteVmQuestion, SnapshotsCard } from "./SnapshotsCard";
import { useSnapshots } from "./snapshots";
import { describeRule, useSolutionsOfVm } from "../solutions/solutions";
import { ConnectionsCard } from "../solutions/ConnectionsCard";
import { countryName } from "../deploy/constraintNames";
import { AddressListCredit, CountryCheck } from "../nodes/Place";
import { rate } from "../billing/useBalance";
import type { AppError } from "../../api/errors";
import { useVmRealtime } from "../../realtime/useVmRealtime";

// Phase 3 · step 1b — the VM detail cockpit (STATIC). Renders the owner-facing
// subset of VirtualMachine: status, spec, access ("how do I connect"), services,
// timestamps, and STATE-AWARE lifecycle actions. Live metrics (VmMetrics) arrive
// over SignalR — that's step 3, not here. Actions/delete are validated server-side.

const TONE_STYLE: Record<BadgeTone, { bg: string; fg: string }> = {
  active:       { bg: "var(--success-soft)", fg: "var(--success)" },
  transitional: { bg: "var(--warning-soft)", fg: "var(--warning)" },
  inert:        { bg: "var(--surface-1)",    fg: "var(--text-secondary)" },
  error:        { bg: "var(--danger-soft)",  fg: "var(--danger)" },
};

function StatusBadge({ vm }: { vm: Pick<VmDetail, "status" | "isRecovering" | "move" | "isRestarting" | "upgrade"> }) {
  const { label, tone } = vmBadge(vm);
  const s = TONE_STYLE[tone];
  return (
    <span style={{ display: "inline-block", padding: "2px 10px", borderRadius: "var(--radius-pill)", fontSize: "var(--text-sm)", fontWeight: "var(--fw-medium)", background: s.bg, color: s.fg }}>
      {label}
    </span>
  );
}

const gib = (b: number) => Math.round(b / 1024 ** 3);

function Card({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <div style={{ border: "1px solid var(--border-subtle)", borderRadius: "var(--radius-card)", padding: "var(--space-5)", background: "var(--surface-1)" }}>
      <h2 style={{ fontFamily: "var(--font-display)", fontSize: "var(--text-md)", fontWeight: 600, marginBottom: "var(--space-3)" }}>{title}</h2>
      {children}
    </div>
  );
}

const Row = ({ k, v }: { k: React.ReactNode; v: React.ReactNode }) => (
  <div style={{ display: "flex", justifyContent: "space-between", gap: 16, padding: "6px 0", borderTop: "1px solid var(--border-subtle)" }}>
    <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{k}</span>
    <span style={{ fontFamily: "var(--font-mono)", fontSize: 12.5, textAlign: "right", minWidth: 0 }}>{v ?? "—"}</span>
  </div>
);

const fmtBytes = (n: number) => {
  if (n < 1024) return `${n} B`;
  const units = ["KB", "MB", "GB", "TB"];
  let v = n / 1024, i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v.toFixed(1)} ${units[i]}`;
};

function Bar({ pct, color }: { pct: number; color?: string }) {
  const clamped = Math.max(0, Math.min(100, pct));
  const tone = color ?? (clamped >= 90 ? "var(--danger)" : clamped >= 70 ? "var(--warning)" : "var(--success)");
  return (
    <div style={{ height: 6, background: "var(--surface-2)", borderRadius: "var(--radius-pill)", overflow: "hidden", marginTop: 4 }}>
      <div style={{ width: `${clamped}%`, height: "100%", background: tone, transition: "width var(--dur) var(--ease)" }} />
    </div>
  );
}

function MetricsPanel({ metrics }: { metrics: VmMetrics }) {
  return (
    <Card title="Live metrics">
      <div style={{ padding: "6px 0", borderTop: "1px solid var(--border-subtle)" }}>
        <div style={{ display: "flex", justifyContent: "space-between", fontSize: "var(--text-sm)" }}>
          <span style={{ color: "var(--text-secondary)" }}>CPU</span>
          <span style={{ fontFamily: "var(--font-mono)", fontSize: 12.5 }}>{metrics.cpuUsagePercent.toFixed(1)}%</span>
        </div>
        <Bar pct={metrics.cpuUsagePercent} />
      </div>
      <div style={{ padding: "6px 0", borderTop: "1px solid var(--border-subtle)" }}>
        <div style={{ display: "flex", justifyContent: "space-between", fontSize: "var(--text-sm)" }}>
          <span style={{ color: "var(--text-secondary)" }}>Memory</span>
          <span style={{ fontFamily: "var(--font-mono)", fontSize: 12.5 }}>{metrics.memoryUsagePercent.toFixed(1)}%</span>
        </div>
        <Bar pct={metrics.memoryUsagePercent} />
      </div>
      <Row k="Disk R / W" v={`${fmtBytes(metrics.diskReadBytes)} / ${fmtBytes(metrics.diskWriteBytes)}`} />
      <Row k="Net RX / TX" v={`${fmtBytes(metrics.networkRxBytes)} / ${fmtBytes(metrics.networkTxBytes)}`} />
    </Card>
  );
}

function WebAddresses({ vm }: { vm: VmDetail }) {
  const running = normalizeStatus(vm.status) === "Running";
  return webAddresses(vm.ingressConfig).map(({ host, pending }, i) => (
    <Row key={host} k={i === 0 ? "Web address" : ""} v={
      <span style={{ overflowWrap: "anywhere" }}>
        {pending ? <>{host} (<Link to="domains">not set up yet</Link>)</>
          : running ? <a href={`https://${host}`} target="_blank" rel="noopener noreferrer">{host} ↗</a>
          : host}
      </span>
    } />
  ));
}

function CopiesCard({ vm, versions }: { vm: VmDetail; versions?: CopyVersions | null }) {
  const copies = copySummary(vm);
  if (!copies) {
    return (
      <Card title="Copies">
        <Row k="Copies to keep" v="none" />
        <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>If its node is lost, the data on this VM is lost too.</p>
      </Card>
    );
  }
  const { fullCopyAt, copying } = copies;
  return (
    <Card title="Copies">
      <Row k="Copies to keep" v={vm.spec.replicationFactor} />
      {versions && (
        <>
          <Row k="Newest version" v={`${versions.newest} (${new Date(versions.newestSince).toLocaleString()})`} />
          <Row k="Version in the copies" v={versions.complete || "none complete yet"} />
        </>
      )}
      <Row k="Last found complete" v={fullCopyAt ? new Date(fullCopyAt).toLocaleString() : "not yet"} />
      {!copying && versions && versions.newest > versions.complete && (
        <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
          Version {versions.newest} is being copied. If that takes long, its progress shows here after about 15 minutes.
        </p>
      )}
      {copying && (
        <>
          <Row k={fullCopyAt ? "Copying changes" : "Copying"} v={`${copying.copied.toLocaleString()} of ${copying.total.toLocaleString()} blocks`} />
          <Bar pct={copying.percent} color="var(--success)" />
          <div style={{ height: 8 }} />
          {copying.holderSilent ? (
            <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>A node with copies can't be reached right now. This is the last known count.</p>
          ) : (
            <>
              <Row k="Speed" v={copying.speed} />
              <Row k="Time left" v={copying.timeLeft} />
            </>
          )}
        </>
      )}
      {fullCopyAt && <CopyReadersNote readers={vm.copyReaders} />}
    </Card>
  );
}

function RevealPasswordButton({ vmId }: { vmId: string }) {
  const { api, signMessage } = useAuth();
  const [busy, setBusy] = useState(false);
  const [pw, setPw] = useState<string | null>(null);
  const [err, setErr] = useState("");
  const [copied, setCopied] = useState(false);

  async function reveal() {
    setBusy(true); setErr("");
    try {
      setPw(await revealPassword(api, vmId, signMessage));
    } catch (e) {
      setErr((e as Error)?.message || "Couldn’t reveal the password.");
    } finally {
      setBusy(false);
    }
  }

  if (pw) {
    return (
      <span style={{ display: "inline-flex", gap: 8, alignItems: "center" }}>
        <code style={{ fontFamily: "var(--font-mono)", fontSize: "var(--text-sm)", padding: "2px 8px", background: "var(--surface-1)", borderRadius: "var(--radius-sm)" }}>{pw}</code>
        <button className="btn-ghost" style={{ fontSize: "var(--text-xs)" }} onClick={() => { navigator.clipboard?.writeText(pw); setCopied(true); }}>
          {copied ? "Copied" : "Copy"}
        </button>
      </span>
    );
  }
  return (
    <span style={{ display: "inline-flex", gap: 8, alignItems: "center" }}>
      <button className="btn-ghost" onClick={reveal} disabled={busy}>
        {busy ? "Sign in wallet…" : "Reveal password"}
      </button>
      {err && <span style={{ color: "var(--danger)", fontSize: "var(--text-xs)", maxWidth: 320 }}>{err}</span>}
    </span>
  );
}

export function VmDetailPage() {
  const { id = "" } = useParams();
  const { api, wallet } = useAuth();
  const navigate = useNavigate();
  const { data, isLoading, error } = useVm(api, id);
  useVmRealtime(id); // live status/access-info via SignalR (subscribe on mount)
  const { data: metrics } = useVmMetrics(api, id); // REST seed + live-patched by useVmRealtime
  const { data: solutions } = useSolutionsOfVm(api, id);
  const action = useVmAction(api);
  const del = useDeleteVm(api);
  const isOwner = wallet.kind === "connected" && wallet.address.toLowerCase() === data?.vm.ownerId?.toLowerCase();
  const { data: snapshots } = useSnapshots(api, id, isOwner);
  const [askingToDelete, setAskingToDelete] = useState(false);

  if (isLoading) return <p style={{ color: "var(--text-secondary)" }}>Loading…</p>;
  if (error) return <p role="alert" style={{ color: "var(--danger)" }}>{(error as AppError)?.message ?? "Couldn't load this VM."}</p>;
  if (!data) return null;

  const vm = data.vm;
  const kept = snapshots?.snapshots.filter((s) => s.state !== "Failed") ?? [];
  const remove = (withSnapshots: boolean) => del.mutate({ id, snapshots: withSnapshots }, { onSuccess: () => navigate("/vms") });

  // Only the link to its snapshots still leads here.
  if (normalizeStatus(vm.status) === "Deleted") {
    return (
      <section style={{ display: "flex", flexDirection: "column", gap: "var(--space-5)" }}>
        <Link to="/vms" style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>← VMs</Link>
        <header style={{ display: "flex", alignItems: "center", gap: 12 }}>
          <h1 style={{ fontFamily: "var(--font-display)", fontWeight: 600 }}>{vm.name}</h1>
          <StatusBadge vm={vm} />
        </header>
        <SnapshotsCard vm={vm} />
      </section>
    );
  }
  const hostTerms = data.hostNode?.terms;
  const stopTime = unpaidStopTime(vm.status, vm.billingInfo?.unpaidStopAt);
  const switchingOver = isSwitchingOver(vm.move);
  const actions = switchingOver || vm.upgrade ? [] : allowedActions(vm.status, vm.complianceHold, vm.isRestarting);

  function onAction(a: VmAction) {
    if (a === "ForceStop" && !window.confirm(`Force stop "${vm.name}"? It is like pulling the plug: unsaved data can be lost.`)) return;
    action.mutate({ id, action: a });
  }
  function onDelete() {
    if (kept.length) return setAskingToDelete(true);
    const affected = solutions?.length ? ` It is missing then in: ${solutions.map((s) => s.solution.name).join(", ")}.` : "";
    if (!window.confirm(`Delete VM "${vm.name}"? This cannot be undone.${affected}`)) return;
    remove(false);
  }

  return (
    <section style={{ display: "flex", flexDirection: "column", gap: "var(--space-5)" }}>
      <div style={{ display: "flex", alignItems: "baseline", gap: 12 }}>
        <Link to="/vms" style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>← VMs</Link>
      </div>

      <header style={{ display: "flex", justifyContent: "space-between", alignItems: "center", flexWrap: "wrap", gap: 12 }}>
        <div style={{ display: "flex", alignItems: "center", gap: 12 }}>
          <h1 style={{ fontFamily: "var(--font-display)", fontWeight: 600 }}>{vm.name}</h1>
          <StatusBadge vm={vm} />
          {vm.complianceHold && <span style={{ fontSize: "var(--text-sm)", color: "var(--warning)" }}>administratively held</span>}
        </div>
        <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
          {actions.map((a) => (
            <button key={a} className="btn-ghost" onClick={() => onAction(a)} disabled={action.isPending}>{a === "ForceStop" ? "Force stop" : a}</button>
          ))}
          {canMigrate(vm) && <Link to="migrate" className="btn-ghost">Size and placement</Link>}
          <button className="btn-ghost" onClick={onDelete} disabled={del.isPending || vm.complianceHold} style={{ color: "var(--danger)", borderColor: "var(--danger)" }}>Delete</button>
        </div>
      </header>

      {askingToDelete && (
        <DeleteVmQuestion name={vm.name} snapshots={kept} busy={del.isPending} onDelete={remove} onCancel={() => setAskingToDelete(false)} />
      )}

      {stopTime && (
        <p role="alert" style={{ color: "var(--warning)", fontSize: "var(--text-sm)" }}>
          Your credit has run out. This VM is being stopped (since {stopTime}). <Link to="/wallet">Buy credits</Link> to start it again.
        </p>
      )}
      {wasStoppedUnpaid(vm.status, vm.stoppedAt, vm.billingInfo?.unpaidStopAt) && (
        <p style={{ color: "var(--warning)", fontSize: "var(--text-sm)" }}>
          Stopped because your credit ran out. The disk is kept: <Link to="/wallet">buy credits</Link>, then start it again.
        </p>
      )}
      {vm.statusMessage && !stopTime && !vm.move && !vm.upgrade && (
        <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{vm.statusMessage}</p>
      )}

      {vm.isRecovering
        ? <MoreNodesForVm api={api} vmId={id} constraints={vm.spec.constraints ?? []} />
        : hostTerms && !vm.move && !isAccepted(hostTerms, vm.spec.acceptedTerms) &&
          <NewTermsOfNode api={api} vmId={id} terms={hostTerms} moveAt={vm.moveForTermsAt} canMove={canMigrate(vm)} />}

      {isOwner && <UpgradeCard vm={vm} snapshots={snapshots} />}

      {vm.move && <MigrationCard id={id} move={vm.move} />}

      <OpenCopies vm={vm} />

      {/* Connectivity: the entry points to the direct-access and custom-domain
          modal-routes (Outlet below). These are relative links → /vms/:id/ports
          and /vms/:id/domains. */}
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        <Link to="ports" className="btn-ghost">Ports &amp; direct access</Link>
        <Link to="domains" className="btn-ghost">Custom domains</Link>
        <a href={`/app/vms/${id}/terminal`} target="_blank" rel="noopener noreferrer" className="btn-ghost">Terminal ↗</a>
        <a href={`/app/vms/${id}/files`} target="_blank" rel="noopener noreferrer" className="btn-ghost">Files ↗</a>
        <RevealPasswordButton vmId={id} />
      </div>

      <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(min(100%, 280px), 1fr))", gap: "var(--space-4)" }}>
        <Card title="Resources">
          <Row k="CPU cores" v={vm.spec.virtualCpuCores} />
          <Row k="Memory" v={`${gib(vm.spec.memoryBytes)} GB`} />
          <Row k="Disk" v={`${gib(vm.spec.diskBytes)} GB`} />
        </Card>

        <Card title="Connect">
          <WebAddresses vm={vm} />
          <SshAccess api={api} vmId={id} running={normalizeStatus(vm.status) === "Running"} createdAt={vm.createdAt} keyOnly={!!vm.spec.sshKeyOnly} />
          <Row k="Private IP" v={vm.networkConfig?.privateIp} />
          {vm.networkConfig?.hostname && <Row k="Hostname" v={vm.networkConfig.hostname} />}
        </Card>

        <Card title="Details">
          {vm.templateName && <Row k="Template" v={<><Link to={`/marketplace/${vm.templateId}`}>{vm.templateName}</Link> {vm.templateVersion}</>} />}
          <Row k="Node" v={data.hostNode?.name ?? vm.nodeId} />
          {countryName(data.hostNode?.country) && <Row k="Country" v={<>{countryName(data.hostNode?.country)}{data.hostNode?.countryConfirmed && <CountryCheck />}</>} />}
          {!!vm.billingInfo?.hourlyRateCrypto && <Row k="Price" v={rate(vm.billingInfo.hourlyRateCrypto)} />}
          <Row k="Created" v={new Date(vm.createdAt).toLocaleString()} />
          {vm.startedAt && <Row k="Started" v={new Date(vm.startedAt).toLocaleString()} />}
          {vm.stoppedAt && <Row k="Stopped" v={new Date(vm.stoppedAt).toLocaleString()} />}
          {data.hostNode?.countryConfirmed && <AddressListCredit />}
        </Card>

        {!!solutions?.length && (
          <Card title="Solutions">
            {solutions.map(({ solution, health }) => {
              const name = solution.parts.find((p) => p.vmId === id)?.name ?? "";
              const rules = solution.rules.filter((r) => r.parts.includes(name)).map(describeRule);
              return (
                <Row key={solution.id} k={<Link to={`/solutions/${solution.id}`}>{solution.name}</Link>}
                  v={<span style={{ color: health.healthy ? undefined : "var(--warning)" }}>{health.healthy ? rules.join("; ") || "all good" : "needs a look"}</span>} />
              );
            })}
          </Card>
        )}

        <Card title="Private connections">
          <ConnectionsCard vm={vm} solutions={solutions ?? []} />
        </Card>

        <CopiesCard vm={vm} versions={data.copies} />

        <SnapshotsCard vm={vm} />

        <CheckCard vm={vm} />

        <ExportCard vm={vm} />

        {normalizeStatus(vm.status) === "Running" && metrics && <MetricsPanel metrics={metrics} />}
      </div>

      {vm.services && vm.services.length > 0 && (
        <Card title="Services">
          {vm.services.map((svc, i) => (
            <Row key={i} k={svc.name} v={String(svc.status)} />
          ))}
        </Card>
      )}

      {!!vm.messages?.length && (
        <ActivityCard
          title="Activity"
          entries={[...vm.messages].reverse()}
          isOwner={isOwner}
          style={{ background: "var(--surface-1)", borderColor: "var(--border-subtle)", padding: "var(--space-4) var(--space-5)" }}
        />
      )}

      {(action.error || del.error) && (
        <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>
          {((action.error || del.error) as AppError)?.message ?? "Action failed."}
        </p>
      )}

      {/* Modal-routes render here: /vms/:id/ports and /vms/:id/domains. */}
      <Outlet />
    </section>
  );
}