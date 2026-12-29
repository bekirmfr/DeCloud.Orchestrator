import { useState, type ReactNode } from "react";
import type { Api } from "../../api/client";
import { acceptAll, isAccepted, NOTHING_ACCEPTED, type AcceptedTerms } from "../nodes/nodeTerms";
import { AcceptNodeTerms, MoreNodesWithTerms } from "../nodes/TermsViews";
import { useNode } from "../nodes/useNodes";
import { isComplete } from "./constraintPresets";
import type { TemplateSpec } from "./deploySubmit";
import { useSchedulingPreview } from "./useDeploy";

/**
 * Extra terms of nodes on a deploy page. For a chosen node they must be accepted (`missing`
 * until then); otherwise the customer may accept some to have more nodes to choose from.
 * `spec` is undefined while the page doesn't know it yet.
 */
export function useDeployTerms(api: Api, nodeId: string | undefined, spec: TemplateSpec | undefined): {
  accepted: AcceptedTerms; missing: boolean; view: ReactNode;
} {
  const [accepted, setAccepted] = useState<AcceptedTerms>(NOTHING_ACCEPTED);
  const { data: node } = useNode(api, nodeId ?? "");
  const { constraints, ...size } = spec ?? {};
  const { data: preview } = useSchedulingPreview(
    api, (constraints ?? []).filter(isComplete), spec?.qualityTier ?? 1, size, !nodeId && !!spec);

  if (nodeId) {
    const missing = !isAccepted(node?.terms, accepted);
    return {
      accepted, missing,
      view: node?.terms && (
        <AcceptNodeTerms terms={node.terms} accepted={!missing}
          onChange={(on) => setAccepted(on ? acceptAll(node.terms!) : NOTHING_ACCEPTED)} />
      ),
    };
  }
  return {
    accepted, missing: false,
    view: preview && <MoreNodesWithTerms fit={preview.eligible} nodes={preview.termsToAccept} accepted={accepted} onChange={setAccepted} />,
  };
}
