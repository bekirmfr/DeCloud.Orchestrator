import { useParams, Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { sameAddress } from "../../auth/deriveStatus";
import { useNode, useMyNodeEarnings, nodeStatus } from "./useNodes";
import { NodeFullSections, NodeAvailability, NodeEarnings, MeasuredProcessor, MeasuredSpeed, Section, pct } from "./NodeSections";
import { NodeTermsForm, TermsList } from "./TermsViews";
import { AddressListCredit, LocationNotConfirmed, Place } from "./Place";

// Phase 5 · Node detail (owner-aware). The owner sees the full breakdown +
// earnings; anyone else sees only what a prospective tenant needs — status,
// location, uptime, and free-vs-total capacity — not the operator's ops detail.
// Admin gets a separate, fuller inspect page (/admin/nodes/:id).

export function NodeDetailPage() {
    const { id = "" } = useParams();
    const { api, session } = useAuth();
    const wallet = session.kind === "authenticated" ? session.address : undefined;
    const { data: n, isLoading, isError } = useNode(api, id);
    const { data: earnings } = useMyNodeEarnings(api);

    if (isLoading) return <p style={{ color: "var(--text-secondary)" }}>Loading…</p>;
    if (isError || !n) return (
        <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-3)" }}>
            <p style={{ color: "var(--danger)" }}>Couldn't load this node.</p>
            <Link className="btn-ghost" to="/nodes" style={{ alignSelf: "start" }}>← Back to nodes</Link>
        </div>
    );

    const st = nodeStatus(n.status, n.isSchedulingReady);
    const owner = sameAddress(n.walletAddress, wallet);

    return (
        <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 820 }}>
            <Link className="btn-ghost" to="/nodes" style={{ alignSelf: "start", fontSize: "var(--text-sm)" }}>← Back to nodes</Link>

            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "flex-start", gap: "var(--space-3)", flexWrap: "wrap" }}>
                <div style={{ flex: "1 1 260px", minWidth: 0 }}>
                    <div style={{ display: "flex", gap: 8, alignItems: "baseline", flexWrap: "wrap" }}>
                        <h1 style={{ margin: 0 }}>{n.name}</h1>
                        <span style={{ color: st.tone, fontSize: "var(--text-xs)", fontWeight: "var(--fw-medium)" }}>● {st.label}</span>
                        {n.isSchedulingReady && <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>scheduling ready</span>}
                        <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}><Place at={n.locality} /></span>
                    </div>
                    {owner && <div style={{ fontFamily: "var(--font-mono)", color: "var(--text-tertiary)", fontSize: "var(--text-xs)", marginTop: 4 }}>{n.id}</div>}
                    {n.description && <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>{n.description}</p>}
                    {st.label === "Maintenance" && (
                        <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
                            This node takes no new VMs for now. VMs that already run on it keep running.
                        </p>
                    )}
                    <LocationNotConfirmed at={n.locality} />
                </div>
                {st.label === "Maintenance"
                    ? <button className="btn-primary" disabled title="This node takes no new VMs during maintenance" style={{ whiteSpace: "nowrap" }}>Deploy here</button>
                    : <Link className="btn-primary" to={`/deploy?node=${n.id}`} style={{ whiteSpace: "nowrap" }}>Deploy here</Link>}
            </div>

            {owner ? (
                <>
                    <NodeFullSections node={n} />
                    <NodeEarnings unsettled={earnings?.[n.id]?.pending} />
                    <NodeTermsForm key={n.id} api={api} node={n} />
                </>
            ) : (
                <>
                    <NodeAvailability node={n} />
                    {n.terms && <Section title="Terms of this node"><div className="node-terms"><TermsList terms={n.terms} /></div></Section>}
                    <Section title="Hardware">
                        <div style={{ display: "flex", flexDirection: "column", gap: 4 }}><MeasuredProcessor node={n} /></div>
                    </Section>
                    <Section title="Network"><MeasuredSpeed node={n} /></Section>
                    <Section title="Reliability">
                        <div style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Uptime {pct(n.uptimePercentage)}</div>
                    </Section>
                </>
            )}
            {n.locality?.ipDerivedCountry && <AddressListCredit />}
        </div>
    );
}