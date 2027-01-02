import { useParams, Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { sameAddress } from "../../auth/deriveStatus";
import { useNode, useMyNodeEarnings, nodeStatus } from "./useNodes";
import { DeployLink } from "../deploy/DeployChooser";
import { NodeEarnings, NodeHead, NodeMachine, NodeNumbers, NodeOverview } from "./NodeSections";
import { NodeTermsForm } from "./TermsViews";
import { AddressListCredit } from "./Place";

// The page of one node. Everyone sees the same page; its owner also sees earnings, the
// machine and the switches for the terms below it. The admin's page is AdminNodeInspectPage.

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

    const takesVms = nodeStatus(n.status, n.isSchedulingReady).label === "Online";
    const owner = sameAddress(n.walletAddress, wallet);

    return (
        <div className="node-page">
            <Link className="btn-ghost" to="/nodes" style={{ alignSelf: "start", fontSize: "var(--text-sm)" }}>← Back to nodes</Link>
            <NodeHead node={n} badge={owner ? "Your node" : undefined}>
                {takesVms
                    ? <DeployLink className="btn-primary" node={n.id}>Deploy here</DeployLink>
                    : <button className="btn-primary" disabled title="This node takes no new VMs now">Deploy here</button>}
            </NodeHead>
            <NodeOverview node={n} />

            {owner && (
                <>
                    <div className="node-private"><h2>Only you see this</h2><span className="node-note">Customers see what is above.</span></div>
                    <div className="node-cards">
                        <div><NodeEarnings unsettled={earnings?.[n.id]?.pending} /><NodeNumbers node={n} /></div>
                        <div><NodeMachine node={n} /></div>
                    </div>
                    <NodeTermsForm key={n.id} api={api} node={n} />
                </>
            )}
            {n.locality?.ipDerivedCountry && <AddressListCredit />}
        </div>
    );
}
