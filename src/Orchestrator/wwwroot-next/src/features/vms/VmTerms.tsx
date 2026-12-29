import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router-dom";
import type { Api } from "../../api/client";
import type { Constraint } from "../deploy/deploySubmit";
import { acceptAll, NOTHING_ACCEPTED, type AcceptedTerms, type NodeTerms } from "../nodes/nodeTerms";
import { MoreNodesWithTerms, TermsList } from "../nodes/TermsViews";
import { useMigrationOptions, type VmSize } from "./migration";

/** Accepting extra terms of nodes for a VM that exists already. */
function useAcceptTerms(api: Api, vmId: string) {
  const qc = useQueryClient();
  return useMutation<boolean, Error, AcceptedTerms>({
    mutationFn: (terms) => api<boolean>(`/api/vms/${vmId}/accepted-terms`, { method: "POST", body: JSON.stringify(terms) }),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ["vm", vmId] }),
      // Now, and not when the owner goes back to the list: it would show the old state first.
      qc.invalidateQueries({ queryKey: ["vms"], refetchType: "all" }),
      qc.invalidateQueries({ queryKey: ["migration-options", vmId] }),
    ]),
  });
}

/** What happens to a VM whose owner doesn't accept the new terms of its node, and when. */
function termsNotice(moveAt?: string | null): string {
  if (!moveAt) return "Accept them, or migrate this VM to another node.";
  const at = new Date(moveAt);
  return at > new Date()
    ? `Accept them, or migrate this VM, by ${at.toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" })}. After that we move it for you, to a node that costs you no more. It is off for some minutes then.`
    : "The time to accept them is over. We move this VM to another node as soon as one fits that costs you no more. Until then it keeps running here.";
}

const Failed = ({ error }: { error: Error | null }) =>
  error && <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{error.message}</p>;

/** The VM's node has terms that its owner hasn't accepted, because they are newer than the VM. */
export function NewTermsOfNode({ api, vmId, terms, moveAt, canMove }: {
  api: Api; vmId: string; terms: NodeTerms; moveAt?: string | null; canMove: boolean;
}) {
  const accept = useAcceptTerms(api, vmId);
  return (
    <div className="node-terms" role="status">
      <strong>The node this VM runs on has new terms</strong>
      <TermsList terms={terms} />
      <p>{termsNotice(moveAt)}</p>
      <Failed error={accept.error} />
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        <button type="button" className="btn-primary" disabled={accept.isPending} onClick={() => accept.mutate(acceptAll(terms))}>I accept</button>
        {canMove && <Link to="migrate" className="btn-ghost">Migrate</Link>}
      </div>
    </div>
  );
}

/** Nodes that could take this VM, moved or rebuilt, if its owner accepted their terms. */
export function MoreNodesForVm({ api, vmId, constraints, size }: {
  api: Api; vmId: string; constraints: Constraint[]; size?: VmSize;
}) {
  const [accepted, setAccepted] = useState(NOTHING_ACCEPTED);
  const { data: options } = useMigrationOptions(api, vmId, constraints, size);
  const accept = useAcceptTerms(api, vmId);
  if (!options?.termsToAccept.length) return null;
  const nothing = accepted.forbidden.length + accepted.conditionsUrls.length === 0;
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-3)", marginTop: "var(--space-3)" }}>
      <MoreNodesWithTerms fit={options.nodes.length + (options.ownNode && !options.ownNodeRejection ? 1 : 0)} nodes={options.termsToAccept} accepted={accepted} onChange={setAccepted} />
      <Failed error={accept.error} />
      {!nothing && (
        <button type="button" className="btn-primary" style={{ alignSelf: "start" }} disabled={accept.isPending}
          onClick={() => accept.mutate(accepted, { onSuccess: () => setAccepted(NOTHING_ACCEPTED) })}>
          Accept these terms
        </button>
      )}
    </div>
  );
}
