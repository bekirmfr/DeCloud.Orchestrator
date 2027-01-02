import { useAuth } from "../../auth/AuthProvider";
import type { VmDetail } from "./useVms";
import { diskStages, moveStages, useCancelMigration, useSwitchOver, type MoveStage, type VmMove } from "./migration";
import "./migration.css";

/** How far a migration is, on the VM's page. */
export function MigrationCard({ id, move }: { id: string; move: VmMove }) {
  const { api } = useAuth();
  const switchOver = useSwitchOver(api, id);
  const cancel = useCancelMigration(api, id);
  const title = move.snapshotId ? "Going back to a snapshot" : move.staysOnNode ? "Changing the size" : `Migrating to ${move.targetNodeName}`;
  const during = move.snapshotId ? "goes back to the snapshot" : `changes ${move.staysOnNode ? "size" : "nodes"}`;
  const busy = switchOver.isPending || cancel.isPending;
  const error = switchOver.error ?? cancel.error;

  return (
    <section className="migration-card" aria-label={title}>
      <h2>{title}</h2>
      {move.offSince && (
        <p className="migration-off">
          The VM has been off since {new Date(move.offSince).toLocaleTimeString(undefined, { timeStyle: "short" })} while it {during}. It starts again by itself.
        </p>
      )}
      <Stages stages={moveStages(move)} />
      {move.step !== "Starting" && (
        <div className="migration-buttons">
          {move.waitForOwner && (
            <button type="button" className="btn-primary" disabled={busy || move.step !== "Ready"} onClick={() => switchOver.mutate()}>
              Switch over
            </button>
          )}
          <button type="button" className="btn-ghost" disabled={busy} onClick={() => cancel.mutate()}>{move.staysOnNode ? "Cancel" : "Cancel migration"}</button>
        </div>
      )}
      {error && <p role="alert" className="migration-error">{error.message}</p>}
    </section>
  );
}

/** How much of a new or rebuilt VM's disk is there. */
export function DiskCard({ vm }: { vm: VmDetail }) {
  const stages = diskStages(vm);
  return stages && (
    <section className="migration-card" aria-label="Preparing the VM">
      <h2>Preparing the VM</h2>
      <Stages stages={stages} />
    </section>
  );
}

export const Stages = ({ stages }: { stages: MoveStage[] }) => (
  <ol className="migration-stages">
    {stages.map((stage) => <Stage key={stage.label} {...stage} />)}
  </ol>
);

function Stage({ label, detail, state, percent }: MoveStage) {
  return (
    <li data-state={state} aria-current={state === "now" ? "step" : undefined}>
      <span className="migration-mark" aria-hidden="true">{state === "done" ? "✓" : ""}</span>
      <div>
        <strong>{label}</strong>
        <span>{detail}</span>
        {percent != null && (
          <div className="migration-bar" role="progressbar" aria-label={label} aria-valuenow={percent} aria-valuemin={0} aria-valuemax={100}>
            <div style={{ width: `${percent}%` }} />
          </div>
        )}
      </div>
    </li>
  );
}
