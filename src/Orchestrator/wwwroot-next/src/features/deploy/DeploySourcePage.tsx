import { useSearchParams } from "react-router-dom";
import { DeployChoices } from "./DeployChooser";

export function DeploySourcePage() {
  const [params] = useSearchParams();
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 900 }}>
      <div>
        <h1 style={{ margin: 0 }}>Deploy</h1>
        <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>
          Choose where your workload comes from.
        </p>
      </div>
      <DeployChoices node={params.get("node")} />
    </div>
  );
}
