import { Link } from "react-router-dom";
import type { ReactNode } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { useVms } from "../vms/useVms";
import { ActivityCard } from "../vms/ActivityCard";
import { useRecentActivity } from "../vms/vmActivity";
import { normalizeStatus, unpaidStopTime, type BadgeTone } from "../vms/vmStatus";
import { vmBadge, isSwitchingOver } from "../vms/migration";
import { HOURS_PER_MONTH, rate, useBalance, runwayDays, formatRunway, LOW_RUNWAY_DAYS } from "../billing/useBalance";
import { useMyNodes, useAllNodes, useMyNodeEarnings } from "../nodes/useNodes";
import { useMyTemplates, statusNum, useMyTemplateEarnings } from "../templates/useTemplates";
import { QUALITY_TIERS, enumNum } from "../templates/templateForm";
import { useMediaQuery, MOBILE_QUERY } from "../../app/useMediaQuery";
import { ConnectOffer } from "../profile/ConnectedAccount";
import { EarnLink } from "../earn/EarnLink";
import type { AppError } from "../../api/errors";
import { Place, VmSpec } from "../vms/VmSpec";

// Phase 3 · the DASHBOARD: operate + fund home (DESIGN §2). Two-column on desktop
// (workloads left, balance right), stacked on mobile; plus Nodes / Templates
// summaries. Status is LIVE (SubscribeToUser); balance/runway POLLS (§6.9).
// Composes from the Meridian layer (.card / .mono / .track / .status-dot).
//
// NOTE: rows show name / locality (host node region · name, mapped from the
// fleet by vm.nodeId) / status / spec. Still missing vs the reference: tier
// (gpuMode/qualityTier) and per-VM hourly rate — add those to VmSummaryDto.

const DOT: Record<BadgeTone, string> = { active: "ok", transitional: "warn", inert: "idle", error: "err" };
const gib = (b: number) => Math.round(b / 1024 ** 3);

function StatusDot({ tone }: { tone: BadgeTone }) {
    return <span aria-hidden className={`status-dot ${DOT[tone]}`} style={{ marginTop: 1 }} />;
}

function CardHead({ title, cap, action }: { title: string; cap?: string; action?: ReactNode }) {
    return (
        <div className="card-h">
            <span className="card-title">{title}</span>
            {cap && <span className="card-cap">{cap}</span>}
            {action}
        </div>
    );
}

export function DashboardPage() {
    const { api, wallet } = useAuth();
    const mobile = useMediaQuery(MOBILE_QUERY);

    const address = wallet.kind === "connected" ? wallet.address : "";

    const { data: vms, isLoading, error } = useVms(api, 1);
    const { data: activity } = useRecentActivity(api);
    const { data: balance } = useBalance(api);
    const { data: nodes } = useMyNodes(api, address || undefined);
    // Whole fleet, from the SAME ["nodes","all"] cache useMyNodes populated — no
    // extra fetch. A workload runs on someone else's node, so the host isn't in
    // "my nodes"; map by id to show its locality on the row.
    const { data: allNodes } = useAllNodes(api);
    const { data: nodeEarnings } = useMyNodeEarnings(api);
    const { data: templates } = useMyTemplates(api);
    const { data: tplEarnings } = useMyTemplateEarnings(api);

    const sym = balance?.tokenSymbol ?? "USDC";
    const days = runwayDays(balance?.balance, balance?.hourlyBurnRate);
    const lowRunway = days != null && days < LOW_RUNWAY_DAYS;
    const runwayFill = days == null ? 100 : Math.max(3, Math.min(100, (days / 30) * 100));

    const nodeById = new Map((allNodes ?? []).map((n) => [n.id, n] as const));

    const active = (vms?.items ?? []).filter((v) => {
        const s = normalizeStatus(v.status);
        // A VM that changes nodes is off for a few minutes, but it comes back by itself.
        return isSwitchingOver(v.move) || (s !== "Deleted" && s !== "Stopped" && s !== "Suspended");
    });

    const runwayLabel = !balance
        ? "—"
        : days != null ? formatRunway(days)
            : active.length > 0 ? "Not currently billed"
                : "No active workloads";

    const nodeCount = nodes?.length ?? 0;
    const nodesReady = (nodes ?? []).filter((n) => n.isSchedulingReady).length;
    const nodesHosted = (nodes ?? []).reduce((a, n) => a + (n.totalVmsHosted ?? 0), 0);
    const nodesUnsettled = Object.values(nodeEarnings ?? {}).reduce((a, e) => a + (e.pending ?? 0), 0);
    const tplCount = templates?.length ?? 0;
    const tplPublished = (templates ?? []).filter((t) => statusNum(t.status) === 1).length;
    const tplDeploys = Object.values(tplEarnings ?? {}).reduce((a, e) => a + (e.deploys ?? 0), 0);
    const tplEarned = Object.values(tplEarnings ?? {}).reduce((a, e) => a + (e.net ?? 0), 0);

    return (
        <section style={{ display: "flex", flexDirection: "column", gap: "var(--space-5)" }}>
            <div>
                <span className="eyebrow muted">Dashboard</span>
                <h1 style={{ margin: "var(--space-2) 0 0" }}>Overview</h1>
            </div>

            <ConnectOffer api={api} />

            {/* Primary row: workloads (wide) + balance (narrow); stacks on mobile. */}
            <div style={{ display: "grid", gridTemplateColumns: mobile ? "minmax(0, 1fr)" : "1.7fr 1fr", gap: "var(--space-4)", alignItems: "start" }}>
                <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", minWidth: 0 }}>
                {/* ── Running workloads ─────────────────────────────────────────── */}
                <section className="card">
                    <CardHead title="Active virtual machines" cap={vms ? `${active.length} shown of ${vms.totalCount}` : undefined} />

                    {isLoading && <p style={{ padding: 18, color: "var(--text-secondary)" }}>Loading…</p>}
                    {error && <p role="alert" style={{ padding: 18, color: "var(--danger)" }}>{(error as AppError)?.message ?? "Couldn't load your workloads."}</p>}
                    {!isLoading && !error && active.length === 0 && (
                        <div style={{ padding: "28px 18px", textAlign: "center" }}>
                            <p style={{ color: "var(--text-secondary)" }}>Nothing running yet.</p>
                            <Link className="btn-primary" to="/marketplace/platform-general/deploy" style={{ marginTop: 12, display: "inline-block" }}>Deploy your first virtual machine</Link>
                        </div>
                    )}

                    {active.map((vm) => {
                        const host = vm.nodeId ? nodeById.get(vm.nodeId) : undefined;
                        const locality = host ? [host.locality?.region, host.name].filter(Boolean).join(" · ") : null;
                        const badge = vmBadge(vm);
                        const gpuOn = enumNum(vm.spec.gpuMode, 0) !== 0;
                        const tier = gpuOn ? "GPU" : (QUALITY_TIERS.find(([n]) => n === enumNum(vm.spec.qualityTier, 0))?.[1] ?? null);
                        const perHour = vm.hourlyRateCrypto;
                        return (
                            <div key={vm.id} style={{ display: "flex", alignItems: "center", gap: 12, flexWrap: "wrap", padding: "14px 18px", borderBottom: "1px solid var(--border-subtle)" }}>
                                <div style={{ display: "flex", alignItems: "flex-start", gap: 10, minWidth: 0, flex: mobile ? "1 1 150px" : "1 1 200px" }}>
                                    <StatusDot tone={badge.tone} />
                                    <div style={{ minWidth: 0 }}>
                                        <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
                                            <Link to={`/vms/${vm.id}`} style={{ color: "var(--text-accent)", fontWeight: "var(--fw-medium)", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{vm.name}</Link>
                                            {/* dot conveys "running"; only spell out transitional/error states */}
                                            {badge.tone !== "active" && <span style={{ fontSize: "var(--text-xs)", color: "var(--text-secondary)" }}>{badge.label}</span>}
                                            {vm.complianceHold && <span style={{ fontSize: "var(--text-xs)", color: "var(--warning)" }}>held</span>}
                                            {vm.move && <span style={{ fontSize: "var(--text-xs)", color: "var(--warning)" }}>{vm.move.staysOnNode ? "changing size" : `migrating to ${vm.move.targetNodeName}`}</span>}
                                        </div>
                                        {unpaidStopTime(vm.status, vm.unpaidStopAt) && (
                                            <div style={{ fontSize: "var(--text-xs)", color: "var(--warning)", marginTop: 1 }}>
                                                Credit ran out, stopping since {unpaidStopTime(vm.status, vm.unpaidStopAt)}
                                            </div>
                                        )}
                                        {locality && <div style={{ fontSize: "var(--text-xs)", color: "var(--text-tertiary)", marginTop: 1 }}><Place>{locality}</Place></div>}
                                    </div>
                                </div>
                                <div style={{ display: "flex", alignItems: "center", gap: 10, flexWrap: "wrap", justifyContent: "flex-start", ...(mobile && { order: 1, flexBasis: "100%", paddingLeft: 18 }) }}>
                                    {tier && <span className={`badge ${gpuOn ? "accent" : "neutral"}`}>{tier}</span>}
                                    <span className="mono" style={{ fontSize: "var(--text-xs)", color: "var(--text-secondary)" }}><VmSpec cpu={vm.spec.virtualCpuCores} memoryGb={gib(vm.spec.memoryBytes)} /></span>
                                </div>
                                {/* On a phone: beside the name, with the size on its own line below. */}
                                {perHour != null && perHour > 0 && (
                                    <div style={{ textAlign: "right", minWidth: 72 }}>
                                        <div className="mono" style={{ fontSize: "var(--text-sm)", color: "var(--text-primary)" }}>≈ {(perHour * HOURS_PER_MONTH).toFixed(2)}/month</div>
                                        <div style={{ fontSize: "var(--text-xs)", color: "var(--text-tertiary)" }}>≈ {perHour.toFixed(4)} credits/h</div>
                                    </div>
                                )}
                            </div>
                        );
                    })}

                    {vms && vms.totalCount > active.length && (
                        <div style={{ padding: "12px 18px" }}>
                            <Link to="/vms" style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>View all {vms.totalCount} virtual machines →</Link>
                        </div>
                    )}
                </section>

                {!!activity?.length && <ActivityCard title="Recent activity" entries={activity} />}
                </div>

                {/* ── Balance ───────────────────────────────────────────────────── */}
                <section className="card">
                    <CardHead title="Credits" />
                    <div style={{ padding: "var(--space-4) 18px", display: "flex", flexDirection: "column", gap: "var(--space-3)" }}>
                        <div>
                            <span className="mono" style={{ fontSize: 30, fontWeight: 500, letterSpacing: "var(--track-snug)" }}>{balance ? balance.balance.toFixed(2) : "—"}</span>
                            <span style={{ color: "var(--text-secondary)", marginLeft: 8 }}>credits</span>
                            {!!balance?.pendingDeposits && <div style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)", marginTop: 2 }}>+{balance.pendingDeposits.toFixed(2)} confirming</div>}
                        </div>

                        <div>
                            <div style={{ display: "flex", justifyContent: "space-between", fontSize: "var(--text-sm)", color: lowRunway ? "var(--warning)" : "var(--text-secondary)", marginBottom: 7 }}>
                                <span>Runway at current usage</span>
                                <span>{runwayLabel}</span>
                            </div>
                            {days != null && (
                                <div className="track"><div className="track-fill" style={{ width: `${runwayFill}%`, background: lowRunway ? "var(--warning-solid)" : "var(--accent)" }} /></div>
                            )}
                        </div>

                        <Link className="btn-ghost" to="/wallet" style={{ width: "100%", justifyContent: "center" }}>Buy credits</Link>
                        <EarnLink api={api} />

                        <Tile label="Current usage" value={balance ? rate(balance.hourlyBurnRate) : "—"} />
                    </div>

                    {lowRunway && (
                        <div role="alert" style={{ padding: "12px 18px", borderTop: "1px solid var(--border-subtle)", background: "var(--warning-soft)", color: "var(--warning)", fontSize: "var(--text-sm)" }}>
                            Your workloads will be stopped if your credits run out. <Link to="/wallet" style={{ color: "inherit", textDecoration: "underline" }}>Buy credits</Link>.
                        </div>
                    )}
                </section>
            </div>

            {/* Secondary row: nodes + templates summaries; stacks on mobile. */}
            <div style={{ display: "grid", gridTemplateColumns: mobile ? "minmax(0, 1fr)" : "1fr 1fr", gap: "var(--space-4)" }}>
                <SummaryCard
                    title="My Nodes" count={nodeCount} noun={nodeCount === 1 ? "node" : "nodes"}
                    to="/nodes?tab=mine" linkLabel="Manage nodes →"
                    empty={nodeCount === 0} emptyMsg="You aren't operating any nodes" emptyTo="/nodes?tab=mine" emptyAction="Run a node →"
                    stats={[
                        { label: "Scheduling-ready", value: `${nodesReady} of ${nodeCount}` },
                        { label: "VMs hosted", value: String(nodesHosted) },
                        { label: "Unsettled", value: `${nodesUnsettled.toFixed(2)} ${sym}` },
                    ]}
                />
                <SummaryCard
                    title="My Templates" count={tplCount} noun={tplCount === 1 ? "template" : "templates"}
                    to="/marketplace?tab=mine" linkLabel="Open My Templates →"
                    empty={tplCount === 0} emptyMsg="You haven't authored any templates" emptyTo="/my-templates/new" emptyAction="Create one →"
                    stats={[
                        { label: "Published", value: `${tplPublished} of ${tplCount}` },
                        { label: "Paid deploys", value: String(tplDeploys) },
                        { label: "Earned", value: `${tplEarned.toFixed(2)} ${sym}` },
                    ]}
                />
            </div>
        </section>
    );
}

function Tile({ label, value, tone }: { label: string; value: string; tone?: string }) {
    return (
        <div style={{ background: "var(--surface-1)", border: "1px solid var(--border-subtle)", borderRadius: "var(--radius)", padding: "var(--space-3)" }}>
            <div style={{ fontSize: "var(--text-xs)", color: "var(--text-tertiary)" }}>{label}</div>
            <div className="mono" style={{ fontSize: "var(--text-md)", fontWeight: 500, marginTop: 3, color: tone ?? "var(--text-primary)" }}>{value}</div>
        </div>
    );
}

function SummaryCard({ title, count, noun, stats, to, linkLabel, empty, emptyMsg, emptyTo, emptyAction }: {
    title: string; count: number; noun: string; stats: { label: string; value: string }[];
    to: string; linkLabel: string; empty: boolean; emptyMsg: string; emptyTo: string; emptyAction: string;
}) {
    return (
        <section className="card">
            <CardHead title={title} action={empty ? undefined : <Link to={to} style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)", whiteSpace: "nowrap" }}>{linkLabel}</Link>} />
            {empty ? (
                <div style={{ padding: "var(--space-5) 18px", display: "flex", alignItems: "center", justifyContent: "space-between", gap: "var(--space-3)", flexWrap: "wrap" }}>
                    <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-sm)" }}>{emptyMsg}</span>
                    <Link to={emptyTo} style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)", whiteSpace: "nowrap" }}>{emptyAction}</Link>
                </div>
            ) : (
                <div style={{ padding: "var(--space-4) 18px", display: "flex", alignItems: "flex-end", gap: "var(--space-5)", flexWrap: "wrap" }}>
                    <div style={{ display: "flex", alignItems: "baseline", gap: 8 }}>
                        <span className="mono" style={{ fontSize: "var(--text-2xl)", fontWeight: 600, letterSpacing: "var(--track-snug)" }}>{count}</span>
                        <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{noun}</span>
                    </div>
                    {stats.map((st) => (
                        <div key={st.label}>
                            <div style={{ fontSize: "var(--text-xs)", color: "var(--text-tertiary)" }}>{st.label}</div>
                            <div className="mono" style={{ fontSize: "var(--text-sm)", fontWeight: 500, marginTop: 1 }}>{st.value}</div>
                        </div>
                    ))}
                </div>
            )}
        </section>
    );
}