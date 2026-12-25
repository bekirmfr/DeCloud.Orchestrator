import type { Api } from "../../api/client";
import { useNode } from "../nodes/useNodes";

/** Which node this deploy goes to, when the user picked one ("Deploy here" → ?node=). */
export function DeployTarget({ api, nodeId }: { api: Api; nodeId: string }) {
    const { data: node } = useNode(api, nodeId);
    return (
        <p style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)", margin: "8px 0 0" }}>
            Deploying to <strong>{node?.name ?? "node"}</strong>{" "}
            <code style={{ fontFamily: "var(--font-mono)", color: "var(--text-tertiary)" }}>{nodeId.slice(0, 8)}…{nodeId.slice(-4)}</code>
        </p>
    );
}
