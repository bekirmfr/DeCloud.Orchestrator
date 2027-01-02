import { useParams, useNavigate, Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { useNode, useRemoveNode } from "./useNodes";
import { NodeHead, NodeMachine, NodeNumbers, NodeOverview } from "./NodeSections";
import { AddressListCredit } from "./Place";

// Phase 5 · Admin node inspect (/admin/nodes/:id). Full detail regardless of
// ownership, plus admin control. Remove is the only admin-callable node action
// (DELETE /api/nodes/{id}, admin-only); deregister is node-self and there's no
// suspend endpoint, so neither is offered — see AdminNodesPage.

export function AdminNodeInspectPage() {
    const { id = "" } = useParams();
    const { api } = useAuth();
    const navigate = useNavigate();
    const { data: n, isLoading, isError } = useNode(api, id);
    const remove = useRemoveNode(api);
    const err = remove.error as Error | undefined;

    function onRemove() {
        if (!n) return;
        if (window.confirm(`Remove node “${n.name}” from the network? This is a hard delete and can't be undone.`)) {
            remove.mutate(n.id, { onSuccess: () => navigate("/admin/nodes") });
        }
    }

    if (isLoading) return <p style={{ color: "var(--text-secondary)" }}>Loading…</p>;
    if (isError || !n) return (
        <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-3)" }}>
            <p style={{ color: "var(--danger)" }}>Couldn't load this node.</p>
            <Link className="btn-ghost" to="/admin/nodes" style={{ alignSelf: "start" }}>← Back to nodes</Link>
        </div>
    );

    return (
        <div className="node-page">
            <Link className="btn-ghost" to="/admin/nodes" style={{ alignSelf: "start", fontSize: "var(--text-sm)" }}>← Back to nodes</Link>
            <NodeHead node={n}>
                <button className="btn-ghost" style={{ color: "var(--danger)", whiteSpace: "nowrap" }} disabled={remove.isPending} onClick={onRemove}>Remove</button>
            </NodeHead>
            {err && <p style={{ color: "var(--danger)" }}>{err.message || "Remove failed."}</p>}
            <p className="node-small">Owner <span className="mono">{n.walletAddress}</span></p>

            <NodeOverview node={n} />
            <div className="node-cards">
                <div><NodeNumbers node={n} /></div>
                <div><NodeMachine node={n} /></div>
            </div>
            {n.locality?.ipDerivedCountry && <AddressListCredit />}
        </div>
    );
}
