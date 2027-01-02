import type { Api } from "../../api/client";
import { mbps, sharedBy, slowerThanPlan } from "../nodes/networkSpeed";
import { useNode } from "../nodes/useNodes";

/** Which node this deploy goes to, when the user picked one ("Deploy here" → ?node=). */
export function DeployTarget({ api, nodeId, bandwidthTier }: { api: Api; nodeId: string; bandwidthTier: number }) {
    const { data: node } = useNode(api, nodeId);
    const slow = slowerThanPlan(node?.networkSpeed, bandwidthTier);
    return (
        <>
            <p style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)", margin: "8px 0 0" }}>
                Deploying to <strong>{node?.name ?? "node"}</strong>{" "}
                <code style={{ fontFamily: "var(--font-mono)", color: "var(--text-tertiary)" }}>{nodeId.slice(0, 8)}…{nodeId.slice(-4)}</code>
            </p>
            {node?.networkSpeed && (
                <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", margin: "4px 0 0" }}>
                    Its network line: {mbps(node.networkSpeed.downloadBitsPerSecond)} down, {mbps(node.networkSpeed.uploadBitsPerSecond)} up,
                    measured to DeCloud's server on {new Date(node.networkSpeed.measuredAt).toLocaleDateString()}{node.runningVms != null && `, ${sharedBy(node.runningVms)}`}.
                </p>
            )}
            {slow && <p role="status" style={{ color: "var(--warning)", fontSize: "var(--text-sm)", margin: "4px 0 0" }}>{slow}</p>}
        </>
    );
}
