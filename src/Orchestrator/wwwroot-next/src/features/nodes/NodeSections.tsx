import type { ReactNode, CSSProperties } from "react";
import { Link } from "react-router-dom";
import { updatesWaiting, type OrchNode, type NodeResources } from "./useNodes";
import { Place } from "./Place";
import { mbps } from "./networkSpeed";
import { claimAndDelivery } from "./processorSpeed";

// Shared node-detail building blocks, used by the user detail page (owner sees
// NodeFullSections + NodeEarnings; a non-owner sees only NodeAvailability) and by
// the admin inspect page (always full). Keeping these here avoids duplicating the
// resource table / health / network markup across the two pages.

export const gb = (b?: number) => (b ? `${Math.round(b / 1024 ** 3)} GB` : "—");
export const num = (n?: number) => (n == null ? "—" : String(n));
export const pct = (n?: number) => (n == null ? "—" : `${n.toFixed(1)}%`);
export const usdc = (n?: number) => (n == null ? "—" : `${Number(n).toFixed(4)} USDC`);
export const dt = (iso?: string) => (iso ? new Date(iso).toLocaleString() : "—");

const th: CSSProperties = { padding: "6px 10px", fontWeight: "var(--fw-medium)", whiteSpace: "nowrap", textAlign: "left" };
const td: CSSProperties = { padding: "6px 10px", verticalAlign: "top" };

export function Section({ title, children }: { title: string; children: ReactNode }) {
    return (
        <section style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
            <strong style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>{title}</strong>
            {children}
        </section>
    );
}

function KV({ k, v }: { k: string; v: ReactNode }) {
    return (
        <div style={{ display: "flex", gap: 8, fontSize: "var(--text-sm)" }}>
            <span style={{ color: "var(--text-tertiary)", flex: "0 0 150px" }}>{k}</span>
            <span style={{ color: "var(--text-secondary)", minWidth: 0 }}>{v}</span>
        </div>
    );
}

// Rounded down, so that it never promises more than there is.
const free = (b: number) => `${Math.floor(b / 1024 ** 3 * 10) / 10} GB`;

/** Non-owner view: just what a prospective tenant needs. What the node offers and what is free of it. */
export function NodeAvailability({ node: { freeResources: f, allocatedResources: a } }: { node: OrchNode }) {
    const rows: [string, number | undefined, number | undefined, (n: number) => string][] = [
        ["Compute pts", f?.computePoints, a?.computePoints, String],
        ["Memory", f?.memoryBytes, a?.memoryBytes, free],
        ["Storage", f?.storageBytes, a?.storageBytes, free],
    ];
    if (a?.gpuVramBytes) rows.push(["Shared GPU memory", f?.gpuVramBytes, a.gpuVramBytes, free]);
    return (
        <Section title="Available capacity">
            <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
                {rows.map(([k, left, offered, text]) => (
                    <KV key={k} k={k} v={left == null || offered == null ? "—"
                        : <><span style={{ color: "var(--text-primary)" }}>{text(left)}</span> free of {text(offered)}</>} />
                ))}
            </div>
        </Section>
    );
}

/** Measured by the server, not what the node says of itself. */
export function MeasuredSpeed({ node: { networkSpeed: s, runningVms } }: { node: OrchNode }) {
    return (
        <>
            <KV k="Network speed" v={s
                ? `${mbps(s.downloadBitsPerSecond)} down, ${mbps(s.uploadBitsPerSecond)} up (to DeCloud's server, ${new Date(s.measuredAt).toLocaleDateString()})`
                : "not measured yet"} />
            {runningVms != null && <KV k="VMs sharing the line" v={`${runningVms} running now`} />}
        </>
    );
}

/** The claim next to what the server measured, and where the other numbers come from. */
export function MeasuredProcessor({ node: { processorSpeed: s } }: { node: OrchNode }) {
    return (
        <>
            <KV k="Processor" v={s
                ? `${claimAndDelivery(s)} (measured by DeCloud's server, ${new Date(s.measuredAt).toLocaleDateString()})`
                : "not measured yet"} />
            <KV k="Memory, storage, GPU" v="as stated by the node's owner" />
        </>
    );
}

/** Owner / admin view: the full resource breakdown across all pools. */
export function NodeFullSections({ node: n }: { node: OrchNode }) {
    const roles = [n.relayInfo ? "Relay" : null, n.dhtInfo ? "DHT" : null, n.blockStoreInfo ? "Block store" : null].filter(Boolean) as string[];
    const updates = updatesWaiting(n);
    const loc = n.locality;
    const rows: [string, NodeResources | undefined][] = [
        ["Total", n.totalResources], ["Offered", n.allocatedResources], ["Used", n.usedResources], ["Reserved", n.reservedResources], ["Free", n.freeResources],
    ];
    return (
        <>
            <Section title="Resources">
                <div style={{ overflowX: "auto", border: "1px solid var(--border-subtle)", borderRadius: "var(--radius-sm)" }}>
                    <table style={{ width: "100%", borderCollapse: "collapse", fontSize: "var(--text-sm)" }}>
                        <thead>
                            <tr style={{ color: "var(--text-tertiary)", background: "var(--surface-2)" }}>
                                <th style={th}></th><th style={th}>Compute pts</th><th style={th}>Memory</th><th style={th}>Storage</th><th style={th}>GPU VRAM</th>
                            </tr>
                        </thead>
                        <tbody>
                            {rows.map(([k, r]) => (
                                <tr key={k} style={{ borderTop: "1px solid var(--border-subtle)" }}>
                                    <td style={{ ...td, color: "var(--text-tertiary)" }}>{k}</td>
                                    <td style={td}>{num(r?.computePoints)}</td>
                                    <td style={td}>{gb(r?.memoryBytes)}</td>
                                    <td style={td}>{gb(r?.storageBytes)}</td>
                                    <td style={td}>{gb(r?.gpuVramBytes)}</td>
                                </tr>
                            ))}
                        </tbody>
                    </table>
                </div>
            </Section>

            <Section title="Hardware">
                <div style={{ display: "flex", flexDirection: "column", gap: 4 }}><MeasuredProcessor node={n} /></div>
            </Section>

            <Section title="Health">
                <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
                    <KV k="Uptime" v={pct(n.uptimePercentage)} />
                    <KV k="VMs hosted" v={num(n.totalVmsHosted)} />
                    <KV k="Successful completions" v={num(n.successfulVmCompletions)} />
                    <KV k="Agent version" v={n.agentVersion || "—"} />
                    <KV k="Architecture" v={n.architecture || "—"} />
                    <KV k="Registered" v={dt(n.registeredAt)} />
                    <KV k="Last heartbeat" v={dt(n.lastHeartbeat)} />
                </div>
            </Section>

            <Section title="Network">
                <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
                    <KV k="Public address" v={n.publicIp ? `${n.publicIp}${n.agentPort ? `:${n.agentPort}` : ""}` : "—"} />
                    <MeasuredSpeed node={n} />
                    <KV k="Behind CGNAT" v={n.isBehindCgnat ? "yes" : "no"} />
                    {(loc?.region || loc?.country) && <KV k="Location" v={<Place at={loc} zone />} />}
                    {loc?.jurisdictionTags && loc.jurisdictionTags.length > 0 && <KV k="Jurisdiction" v={loc.jurisdictionTags.join(", ")} />}
                </div>
            </Section>

            {roles.length > 0 && (
                <Section title="Roles">
                    <div style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{roles.join(" · ")}</div>
                    {updates && (
                        <p style={{ margin: 0, color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
                            <span style={{ color: "var(--warning)" }}>Update ready: {updates}.</span>{" "}
                            To install it, run these on the node, one after the other: <code>sudo decloud logout</code>,{" "}
                            <code>sudo decloud system-vms update</code>, <code>sudo decloud login</code>.
                        </p>
                    )}
                </Section>
            )}
        </>
    );
}

export function NodeEarnings({ unsettled }: { unsettled?: number }) {
    // Per-node earnings from the settlement ledger are only reliable for the
    // UNSETTLED (accruing) amount — settled records are pruned, and settled
    // earnings are withdrawn per wallet, not per node, on the Wallet page.
    return (
        <Section title="Earnings">
            <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
                <KV k="Unsettled" v={usdc(unsettled)} />
            </div>
            <p style={{ margin: "8px 0 0", color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
                Earned by this node and not added to the payout contract yet. Withdraw earnings on the{" "}
                <Link to="/wallet" style={{ color: "var(--text-accent)" }}>Wallet</Link> page.
            </p>
        </Section>
    );
}