import { useId, useState, type FormEvent } from "react";
import { useNavigate } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { credits, rate } from "../billing/useBalance";
import { formatSize } from "./fileFormat";
import {
  COPIES, isUnfinished, mostForNew, snapshotProgress, snapshotState, useDeleteSnapshot, useGoBack, useSnapshots, useTakeSnapshot,
  useVmFromSnapshot, type Snapshot, type Snapshots,
} from "./snapshots";
import type { VmDetail } from "./useVms";
import { canExport } from "./vmExport";
import { normalizeStatus } from "./vmStatus";
import "./snapshots.css";

/** The snapshots that the owner took of this VM. */
export function SnapshotsCard({ vm }: { vm: VmDetail }) {
  const { api, wallet } = useAuth();
  const isOwner = wallet.kind === "connected" && wallet.address.toLowerCase() === vm.ownerId?.toLowerCase();
  const { data, error } = useSnapshots(api, vm.id, isOwner);
  const [taking, setTaking] = useState(false);

  // The same VMs as can be exported: running or off, not held, not on the move, with a disk.
  const canTake = canExport(vm) && !data?.snapshots.some(isUnfinished);
  if (!isOwner || (!canExport(vm) && !data?.snapshots.length)) return null;

  return (
    <section className="snapshots-card" aria-label="Snapshots">
      <h2>Snapshots</h2>
      {error && <p role="alert" className="snapshots-error">{error.message}</p>}
      {data && !data.snapshots.length && !taking && (
        <p>Keep the disk as it is at one moment. You can go back to it later, or start a new VM from it.</p>
      )}
      {!!data?.snapshots.length && (
        <ul>
          {[...data.snapshots].reverse().map((s) => (
            <li key={s.id}><Row vm={vm} snapshot={s} fee={data.newVmFee} onTakeFirst={canTake ? () => setTaking(true) : undefined} /></li>
          ))}
        </ul>
      )}
      {data && canTake && (taking
        ? <TakeForm vm={vm} snapshots={data} onClose={() => setTaking(false)} />
        : <button type="button" className="btn-ghost" onClick={() => setTaking(true)}>Take a snapshot</button>)}
    </section>
  );
}

function TakeForm({ vm, snapshots, onClose }: { vm: VmDetail; snapshots: Snapshots; onClose: () => void }) {
  const { api } = useAuth();
  const take = useTakeSnapshot(api, vm.id);
  const [name, setName] = useState("");
  const [copies, setCopies] = useState<number>(1);
  const id = useId();

  function onSubmit(e: FormEvent) {
    e.preventDefault();
    take.mutate({ name: name.trim(), copies }, { onSuccess: onClose });
  }

  return (
    <form onSubmit={onSubmit}>
      <label htmlFor={`${id}-name`}>Name</label>
      <input id={`${id}-name`} value={name} maxLength={60} required autoFocus placeholder="before the update" onChange={(e) => setName(e.target.value)} />
      <label htmlFor={`${id}-copies`}>Kept on</label>
      <select id={`${id}-copies`} value={copies} onChange={(e) => setCopies(Number(e.target.value))}>
        {COPIES.map((n) => <option key={n} value={n}>{n === 1 ? "1 other node" : `${n} other nodes`}</option>)}
      </select>
      <p>
        At most {rate(mostForNew(snapshots, copies))}, until you delete it. What the VM's copies or older snapshots hold already is not charged again.
      </p>
      <p>The VM keeps running. Programs find their files as after a power cut, so close what must not be cut off, or shut the VM down first.</p>
      <div className="snapshots-buttons">
        <button type="submit" className="btn-primary" disabled={take.isPending || !name.trim()}>{take.isPending ? "Starting…" : "Take the snapshot"}</button>
        <button type="button" className="btn-ghost" onClick={onClose}>Cancel</button>
      </div>
      {take.error && <p role="alert" className="snapshots-error">{take.error.message}</p>}
    </form>
  );
}

function Row({ vm, snapshot: s, fee, onTakeFirst }: { vm: VmDetail; snapshot: Snapshot; fee: number; onTakeFirst?: () => void }) {
  const { api } = useAuth();
  const remove = useDeleteSnapshot(api, vm.id);
  const [asking, setAsking] = useState<"back" | "new" | null>(null);
  const progress = snapshotProgress(s);
  const ready = s.state === "Ready";

  function onDelete() {
    if (s.state !== "Failed" && !window.confirm(`Delete the snapshot "${s.name}"? This cannot be undone. The VM itself stays as it is.`)) return;
    remove.mutate(s.id);
  }

  return (
    <details>
      <summary>
        <span>{s.name}</span>
        <span data-state={s.state}>{snapshotState(s)}</span>
        {progress && (
          <span className="snapshots-progress">
            <span className="snapshots-bar" role="progressbar" aria-label={s.name} aria-valuenow={progress.percent} aria-valuemin={0} aria-valuemax={100}>
              <span style={{ width: `${progress.percent}%` }} />
            </span>
            {progress.text}
          </span>
        )}
      </summary>

      {s.state === "Failed" ? <p>{s.error}</p> : (
        <dl>
          {s.takenAt && <><dt>Taken</dt><dd>{new Date(s.takenAt).toLocaleString()}</dd></>}
          {s.blocks > 0 && <><dt>Size</dt><dd>{formatSize(s.blocks * 1024 ** 2)}</dd></>}
          {s.keptUntil && <><dt>Kept until</dt><dd>{new Date(s.keptUntil).toLocaleString()}</dd></>}
          <dt>Kept on</dt><dd>{s.copiesNow} of {s.copies} other {s.copies === 1 ? "node" : "nodes"}</dd>
          {ready && <><dt>Price now</dt><dd>{rate(s.perHour)}</dd></>}
          {ready && s.mostPerHour > s.perHour && <><dt>At most</dt><dd>{rate(s.mostPerHour)}</dd></>}
        </dl>
      )}
      {ready && s.mostPerHour > s.perHour && (
        <p>It costs less now because the VM's copies or older snapshots hold the same data.</p>
      )}
      {s.deletedOn && (
        <p role="alert" className="snapshots-warning">Your credit has run out. Without new credit this snapshot is deleted on {new Date(s.deletedOn).toLocaleDateString()}.</p>
      )}

      {asking === "back" ? <GoBack vm={vm} snapshot={s} onTakeFirst={onTakeFirst} onClose={() => setAsking(null)} />
        : asking === "new" ? <NewVm vm={vm} snapshot={s} fee={fee} onClose={() => setAsking(null)} />
        : (
          <div className="snapshots-buttons">
            {ready && <button type="button" className="btn-ghost" onClick={() => setAsking("new")}>New VM from it</button>}
            {ready && canExport(vm) && <button type="button" className="btn-ghost" onClick={() => setAsking("back")}>Go back to it</button>}
            <button type="button" className="btn-ghost snapshots-delete" disabled={remove.isPending} onClick={onDelete}>{s.state === "Failed" ? "Remove" : "Delete"}</button>
          </div>
        )}
      {remove.error && <p role="alert" className="snapshots-error">{remove.error.message}</p>}
    </details>
  );
}

function GoBack({ vm, snapshot, onTakeFirst, onClose }: { vm: VmDetail; snapshot: Snapshot; onTakeFirst?: () => void; onClose: () => void }) {
  const { api } = useAuth();
  const goBack = useGoBack(api, vm.id);
  return (
    <div className="snapshots-question" role="group" aria-label="Go back">
      <p><strong>Everything on the VM since {new Date(snapshot.takenAt ?? snapshot.createdAt).toLocaleString()} is lost.</strong>{" "}
        {normalizeStatus(vm.status) === "Running" ? "The VM shuts down for a moment and starts again with the old disk." : "The VM starts with the old disk."}</p>
      <div className="snapshots-buttons">
        <button type="button" className="btn-primary" disabled={goBack.isPending} onClick={() => goBack.mutate(snapshot.id, { onSuccess: onClose })}>Go back</button>
        {onTakeFirst && <button type="button" className="btn-ghost" onClick={() => { onClose(); onTakeFirst(); }}>Take a snapshot first</button>}
        <button type="button" className="btn-ghost" onClick={onClose}>Cancel</button>
      </div>
      {goBack.error && <p role="alert" className="snapshots-error">{goBack.error.message}</p>}
    </div>
  );
}

function NewVm({ vm, snapshot, fee, onClose }: { vm: VmDetail; snapshot: Snapshot; fee: number; onClose: () => void }) {
  const { api } = useAuth();
  const navigate = useNavigate();
  const create = useVmFromSnapshot(api, vm.id);
  const [name, setName] = useState(`${vm.name}-2`);
  const id = useId();

  function onSubmit(e: FormEvent) {
    e.preventDefault();
    create.mutate({ id: snapshot.id, name: name.trim() }, { onSuccess: (newId) => navigate(`/vms/${newId}`) });
  }

  return (
    <form onSubmit={onSubmit}>
      <label htmlFor={id}>Name of the new VM</label>
      <input id={id} value={name} required autoFocus onChange={(e) => setName(e.target.value)} />
      <p>
        It gets the size, rules and password of {vm.name}, on any node that fits, and costs what such a VM costs{fee > 0 && `, plus ${credits(fee)} once for its template`}.
        {normalizeStatus(vm.status) !== "Deleted" && ` ${vm.name} stays as it is.`}
      </p>
      <div className="snapshots-buttons">
        <button type="submit" className="btn-primary" disabled={create.isPending || !name.trim()}>{create.isPending ? "Creating…" : "Create the VM"}</button>
        <button type="button" className="btn-ghost" onClick={onClose}>Cancel</button>
      </div>
      {create.error && <p role="alert" className="snapshots-error">{create.error.message}</p>}
    </form>
  );
}

/** Deleting a VM that has snapshots: they can stay, and then go on costing what they do without its copies. */
export function DeleteVmQuestion({ name, snapshots, busy, onDelete, onCancel }: {
  name: string; snapshots: Snapshot[]; busy: boolean; onDelete: (withSnapshots: boolean) => void; onCancel: () => void;
}) {
  const one = snapshots.length === 1;
  const now = snapshots.reduce((sum, s) => sum + s.perHour, 0);
  const most = snapshots.reduce((sum, s) => sum + s.mostPerHour, 0);
  return (
    <section className="snapshots-card" aria-label="Delete the VM">
      <h2>Delete VM "{name}"?</h2>
      <p>
        This cannot be undone. {one ? "Its snapshot" : `Its ${snapshots.length} snapshots`} can stay, to start a new VM from later. {one ? "It then costs" : "They then cost"} {rate(now, most)}.
      </p>
      <div className="snapshots-buttons">
        <button type="button" className="btn-ghost snapshots-delete" disabled={busy} onClick={() => onDelete(false)}>Delete VM, keep {one ? "snapshot" : "snapshots"}</button>
        <button type="button" className="btn-ghost snapshots-delete" disabled={busy} onClick={() => onDelete(true)}>Delete everything</button>
        <button type="button" className="btn-ghost" disabled={busy} onClick={onCancel}>Cancel</button>
      </div>
    </section>
  );
}
