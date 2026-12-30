import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { useDeletedVmsWithSnapshots } from "./snapshots";

/** Under the list of VMs: snapshots that are still kept and paid for although their VM is gone. */
export function DeletedVmsWithSnapshots() {
  const { api } = useAuth();
  const { data } = useDeletedVmsWithSnapshots(api);
  if (!data?.length) return null;
  return (
    <details style={{ marginTop: "var(--space-5)" }}>
      <summary style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Snapshots of deleted VMs ({data.reduce((sum, vm) => sum + vm.snapshots, 0)})</summary>
      <ul style={{ listStyle: "none", padding: 0, margin: "var(--space-2) 0 0" }}>
        {data.map((vm) => (
          <li key={vm.id} style={{ display: "flex", justifyContent: "space-between", gap: 12, padding: "10px 0", borderTop: "1px solid var(--border-subtle)" }}>
            <Link to={`/vms/${vm.id}`} style={{ color: "var(--text-accent)" }}>{vm.name}</Link>
            <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{vm.snapshots === 1 ? "1 snapshot" : `${vm.snapshots} snapshots`}</span>
          </li>
        ))}
      </ul>
    </details>
  );
}
