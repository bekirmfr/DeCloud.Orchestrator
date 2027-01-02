import type { ReactNode } from "react";
import { Link } from "react-router-dom";
import { ago, nodeStatus, updatesWaiting, type OrchNode, type NodeResources } from "./useNodes";
import { LocationNotConfirmed, PlaceInWords } from "./Place";
import { mbps } from "./networkSpeed";
import { delivered } from "./processorSpeed";
import { NODE_USES } from "./nodeTerms";
import { ConditionsLink } from "./TermsViews";
import { CopyButton } from "../direct-access/CopyButton";
import { jurisdictionName } from "../deploy/constraintNames";
import { cores } from "../vms/VmSpec";
import "./nodePage.css";

// The parts of a node's page. Everyone sees NodeHead and NodeOverview; the owner and
// the admin also see NodeMachine and NodeNumbers, the owner NodeEarnings on top.

const num = (n?: number) => (n == null ? "—" : String(n));
const day = (iso: string) => new Date(iso).toLocaleDateString(undefined, { day: "numeric", month: "short" });

// Rounded down, so that it never promises more than there is.
const gb = (b: number) => {
    const n = b / 1024 ** 3;
    return `${n < 100 ? Math.floor(n * 10) / 10 : Math.floor(n)} GB`;
};

const DOTS: Record<string, string> = { Online: "ok", Maintenance: "warn", Draining: "warn", Suspended: "err" };

/** Name, state and place, with what the page's reader can do (children) next to it. */
export function NodeHead({ node: n, badge, children }: { node: OrchNode; badge?: string; children: ReactNode }) {
    const { label } = nodeStatus(n.status, n.isSchedulingReady);
    return (
        <div className="node-head">
            <div>
                <h1>{n.name}{badge && <span className="badge accent">{badge}</span>}</h1>
                <div className="node-facts">
                    <span><span className={`status-dot ${DOTS[label] ?? "idle"}`} />{label}{label === "Online" && ", takes new VMs"}</span>
                    <PlaceInWords at={n.locality} />
                    {n.uptimePercentage != null && <span>{n.uptimePercentage.toFixed(1)}% uptime</span>}
                </div>
                {n.description && <p className="node-note" style={{ marginTop: "var(--space-2)" }}>{n.description}</p>}
                {label === "Maintenance" && (
                    <p className="node-note" style={{ marginTop: "var(--space-2)" }}>
                        This node takes no new VMs for now. VMs that already run on it keep running.
                    </p>
                )}
                <LocationNotConfirmed at={n.locality} />
            </div>
            {children}
        </div>
    );
}

function Capacity({ name, free, offered, text, note }: {
    name: string; free?: number; offered?: number; text: (n: number) => string; note?: string;
}) {
    const used = free == null || !offered ? null : Math.round(100 * (1 - free / offered));
    return (
        <div className="card">
            <span className="node-note">{name}</span>
            {used == null ? <span className="n none">—</span> : (
                <>
                    <span className="n">{text(free!)} <small>free of {text(offered!)}</small></span>
                    <div className="track"><div className="track-fill" style={{ width: `${used}%` }} /></div>
                    <span className="node-small">{note ?? `${used}% in use`}</span>
                </>
            )}
        </div>
    );
}

/** What the node offers, and what a new VM can still get of it. */
export function NodeCapacity({ node: { freeResources: f, allocatedResources: a, gpuModel } }: { node: OrchNode }) {
    return (
        <div className="node-capacity">
            <Capacity name="Compute points" free={f?.computePoints} offered={a?.computePoints} text={String} note="1 point = 1 Burstable core" />
            <Capacity name="Memory" free={f?.memoryBytes} offered={a?.memoryBytes} text={gb} />
            <Capacity name="Storage" free={f?.storageBytes} offered={a?.storageBytes} text={gb} />
            {a?.gpuVramBytes
                ? <Capacity name="Shared GPU memory" free={f?.gpuVramBytes} offered={a.gpuVramBytes} text={gb} note={gpuModel ?? undefined} />
                : (
                    <div className="card">
                        <span className="node-note">GPU</span>
                        <span className="n none">{gpuModel ? "Not shared" : "None"}</span>
                        {gpuModel && <span className="node-small">{gpuModel}</span>}
                    </div>
                )}
        </div>
    );
}

function Card({ title, note, children }: { title: string; note?: string; children: ReactNode }) {
    return (
        <section className="card">
            <div className="card-h"><h2 className="card-title">{title}</h2>{note && <span className="node-small">{note}</span>}</div>
            {children}
        </section>
    );
}

function Row({ k, small, children }: { k: string; small?: ReactNode; children: ReactNode }) {
    return (
        <div className="card-row">
            <span>{k}</span>
            <span>{children}{small && <span className="node-small">{small}</span>}</span>
        </div>
    );
}

/** What everyone sees. The server measures processor and network; the rest is the owner's word. */
export function NodeOverview({ node: n }: { node: OrchNode }) {
    const { processorSpeed: cpu, networkSpeed: net, runningVms, terms } = n;
    const tags = n.locality?.jurisdictionTags ?? [];
    const line = runningVms ? `shared with ${runningVms} running ${runningVms === 1 ? "VM" : "VMs"}` : "no VM uses it now";
    return (
        <>
            <NodeCapacity node={n} />
            <div className="node-cards">
                <Card title="Performance" note="measured by DeCloud">
                    <Row k="Processor" small={cpu ? `${delivered(cpu)}, measured ${day(cpu.measuredAt)}` : "not measured yet"}>
                        {[n.cpuModel?.replace(/\((R|TM)\)/gi, ""), cpu && cores(cpu.claimedCores)].filter(Boolean).join(", ")}
                    </Row>
                    <Row k="Internet" small={net ? `to DeCloud's server, ${line}, measured ${day(net.measuredAt)}` : line}>
                        {net ? `${mbps(net.downloadBitsPerSecond)} down, ${mbps(net.uploadBitsPerSecond)} up` : "not measured yet"}
                    </Row>
                </Card>
                <Card title="Good to know">
                    {tags.length > 0 && <Row k="Legal area">{tags.map(jurisdictionName).join(", ")}</Row>}
                    {n.registeredAt && (
                        <Row k="On DeCloud since">{new Date(n.registeredAt).toLocaleDateString(undefined, { month: "long", year: "numeric" })}</Row>
                    )}
                    {!terms && <Row k="Extra terms">None</Row>}
                    {!!terms?.forbidden.length && (
                        <Row k="Not allowed here">{NODE_USES.filter((u) => terms.forbidden.includes(u.use)).map((u) => u.name).join(", ")}</Row>
                    )}
                    {terms?.conditionsUrl && <Row k="Extra terms"><ConditionsLink url={terms.conditionsUrl} /></Row>}
                </Card>
            </div>
            <p className="node-small">Processor model, memory, storage and GPU are stated by the node's owner.</p>
        </>
    );
}

/** For the owner and the admin. */
export function NodeMachine({ node: n }: { node: OrchNode }) {
    const roles = [n.relayInfo && "Relay", n.dhtInfo && "DHT", n.blockStoreInfo && "Block store"].filter(Boolean);
    const updates = updatesWaiting(n);
    return (
        <Card title="Machine">
            <Row k="Last contact"><span title={n.lastHeartbeat && new Date(n.lastHeartbeat).toLocaleString()}>{ago(n.lastHeartbeat)}</span></Row>
            <Row k="Node software">{[n.agentVersion, n.architecture].filter(Boolean).join(", ") || "—"}</Row>
            <Row k="Public address" small={n.isBehindCgnat && "behind CGNAT, reached through a relay"}>
                <span className="mono">{n.publicIp ? `${n.publicIp}${n.agentPort ? `:${n.agentPort}` : ""}` : "—"}</span>
            </Row>
            {n.locality?.zone && <Row k="Zone">{n.locality.zone}</Row>}
            <Row k="VMs hosted so far">{num(n.totalVmsHosted)}, {num(n.successfulVmCompletions)} completed</Row>
            {roles.length > 0 && <Row k="Also works as">{roles.join(", ")}</Row>}
            {updates && (
                <div className="node-card-body">
                    <p className="node-note">
                        <span style={{ color: "var(--warning)" }}>Update ready: {updates}.</span>{" "}
                        To install it, run these on the node, one after the other: <code>sudo decloud logout</code>,{" "}
                        <code>sudo decloud system-vms update</code>, <code>sudo decloud login</code>.
                    </p>
                </div>
            )}
            <Row k="Node ID"><span className="mono">{n.id}</span> <CopyButton text={n.id} /></Row>
        </Card>
    );
}

/** For the owner and the admin: every pool. */
export function NodeNumbers({ node: n }: { node: OrchNode }) {
    const rows: [string, NodeResources | undefined][] = [
        ["Total", n.totalResources], ["Offered", n.allocatedResources], ["Used", n.usedResources], ["Reserved", n.reservedResources], ["Free", n.freeResources],
    ];
    const size = (b?: number) => (b ? gb(b) : "—");
    return (
        <Card title="All numbers">
            <div className="node-numbers">
                <table>
                    <thead><tr><th></th><th>Points</th><th>Memory</th><th>Storage</th><th>GPU</th></tr></thead>
                    <tbody>
                        {rows.map(([k, r]) => (
                            <tr key={k}>
                                <th scope="row">{k}</th>
                                <td>{num(r?.computePoints)}</td><td>{size(r?.memoryBytes)}</td><td>{size(r?.storageBytes)}</td><td>{size(r?.gpuVramBytes)}</td>
                            </tr>
                        ))}
                    </tbody>
                </table>
            </div>
        </Card>
    );
}

/**
 * Only what is not settled yet is known for one node: settled records are pruned, and
 * settled earnings are withdrawn per wallet on the Wallet page.
 */
export function NodeEarnings({ unsettled }: { unsettled?: number }) {
    return (
        <Card title="Earnings">
            <Row k="Not in the payout contract yet"><span className="mono">{unsettled == null ? "—" : `${unsettled.toFixed(4)} USDC`}</span></Row>
            <Row k="Ready to withdraw"><Link to="/wallet">See the Wallet page</Link></Row>
        </Card>
    );
}
