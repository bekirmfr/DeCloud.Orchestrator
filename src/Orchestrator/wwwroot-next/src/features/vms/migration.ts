import type { NetworkSpeed } from "../nodes/networkSpeed";
import { keepPreviousData, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import type { Constraint, SchedulingPreview } from "../deploy/deploySubmit";
import { useDebounced } from "../deploy/useDeploy";
import type { VmDetail } from "./useVms";
import { copySpeed, isStalled, timeLeft } from "./vmCopies";
import { normalizeStatus, vmStatusBadge, type BadgeTone } from "./vmStatus";

// Another size, other placement rules or another node for a VM on its owner's request (VmMigrationController). How far
// it is comes with the VM itself, as vm.move; the server does every step on its own.

export type VmMoveStep = "Copying" | "Ready" | "Stopping" | "LastCopy" | "Starting";

/** How far the blocks of a disk are that a node gets. */
export interface ArrivingBlocks {
  blocksThere?: number | null;   // null = not counted yet
  blocksTotal?: number | null;
  blocksPerMinute?: number | null; // moving average; null = still measuring
}

export interface VmMove extends ArrivingBlocks {
  targetNodeName: string;
  waitForOwner: boolean;
  staysOnNode?: boolean;         // it only gets a new size: Stopping, then Starting
  snapshotId?: string | null;    // it goes back to this snapshot: Copying (its node builds the disk), Stopping, Starting
  step: VmMoveStep;
  offSince?: string | null;
}

export interface MigrationNode {
  nodeId: string;
  name: string;
  country?: string | null;
  countryConfirmed?: boolean;
  region?: string | null;
  hourlyRate: number;
  uptimePercentage: number;
  networkSpeed?: NetworkSpeed | null;
  breaks?: string[];             // rules of its solutions that wouldn't hold with the VM there
}

export interface MigrationOptions {
  totalOnline: number;           // without the node the VM is on
  rejectionReasons: SchedulingPreview["rejectionReasons"];
  nodes: MigrationNode[];        // the best match first
  currentHourlyRate: number;
  ownNode?: MigrationNode | null;
  ownNodeRejection?: string | null; // why the VM can't stay there
  newSize: boolean;
  fixedRules: Constraint[];         // of the template's author
  termsToAccept: SchedulingPreview["termsToAccept"];
}

export interface VmSize { virtualCpuCores: number; memoryBytes: number; diskBytes: number }

/** What applying it does to the VM, step by step. */
export function whatHappens(stays: boolean, newSize: boolean, changed: boolean): string[] {
  if (!stays) return [
    "A full copy is made on the new node. Your VM keeps running.",
    "The VM is shut down normally and the last changes are copied.",
    `It starts on the new node${newSize ? " with its new size" : ""}. Expect it to be off for some minutes.`,
  ];
  if (newSize) return [
    "The VM is shut down normally.",
    "Its node changes the size and starts it again. Expect it to be off for a minute or two.",
  ];
  return [changed ? "The new rules are saved. Your VM keeps running where it is." : "Nothing. The VM has this size and these rules already."];
}

/** From the shutdown on: the VM is off, and nobody can use it or change its state. */
export const isSwitchingOver = (move?: VmMove | null) =>
  !!move && (move.step === "Stopping" || move.step === "LastCopy" || move.step === "Starting");

/** What a VM's badge says. Its own status only tells what the old or new node does with it. */
export const vmBadge = (vm: Pick<VmDetail, "status" | "isRecovering" | "move" | "isRestarting" | "upgrade">): { label: string; tone: BadgeTone } =>
  isSwitchingOver(vm.move) ? (vm.move?.snapshotId ? { label: "Going back", tone: "transitional" }
    : vm.move?.staysOnNode ? { label: "Changing size", tone: "transitional" } : vmStatusBadge("Migrating"))
    : vm.upgrade ? { label: vm.upgrade.stage === "GoingBack" ? "Going back" : "Upgrading", tone: "transitional" }
    : vm.isRestarting ? { label: "Restarting", tone: "transitional" }
    : vmStatusBadge(vm.status, vm.isRecovering);

/** What the list says next to its name. */
export const moveNote = (move: VmMove) =>
  move.snapshotId ? "going back to a snapshot" : move.staysOnNode ? "changing size" : `migrating to ${move.targetNodeName}`;

/** Whether to offer it. The server decides (VmMover.StartAsync). A container has no disk to copy. */
export function canMigrate(vm: Pick<VmDetail, "status" | "complianceHold" | "move" | "spec" | "upgrade">): boolean {
  const container = vm.spec.deploymentMode === 1 || vm.spec.deploymentMode === "Container";
  return normalizeStatus(vm.status) === "Running" && !vm.complianceHold && !vm.move && !vm.upgrade && !container;
}

export interface MoveStage { label: string; detail: string; state: "done" | "now" | "next"; percent?: number }

/** " · 13 blocks/min · about 2.7 h left" */
function pace(blocksLeft: number, perMinute?: number | null): string {
  if (perMinute == null) return " · measuring the speed…";
  if (isStalled(perMinute)) return " · almost nothing copied lately";
  return ` · ${copySpeed(perMinute)} · ${timeLeft(blocksLeft, perMinute)} left`;
}

/** What the owner of a new or rebuilt VM sees until it starts. Null: its disk is not fetched from anywhere. */
export function diskStages(vm: Pick<VmDetail, "status" | "move" | "diskBuild" | "fromSnapshot">): MoveStage[] | null {
  const { blocksThere: there, blocksTotal: total, blocksPerMinute } = vm.diskBuild ?? {};
  if (normalizeStatus(vm.status) !== "Provisioning" || vm.move || there == null || !total) return null;
  const here = there >= total;
  return [
    {
      label: vm.fromSnapshot ? "Get the disk from the snapshot" : "Get the disk from its copy", state: here ? "done" : "now",
      ...(!here && { percent: Math.floor((there / total) * 100) }),
      detail: here ? "All blocks are there."
        : `${there.toLocaleString("en")} of ${total.toLocaleString("en")} blocks${pace(total - there, blocksPerMinute)}`,
    },
    { label: "Start the VM", state: here ? "now" : "next", detail: here ? "The node puts the disk together and starts the VM." : "Starts by itself when the disk is there." },
  ];
}

/** The things an owner sees happen. */
export function moveStages(move: VmMove): MoveStage[] {
  if (move.snapshotId) {
    const { blocksThere: done, blocksTotal: all } = move;
    const counted = done != null && !!all;
    const at = ["Copying", "Stopping", "Starting"].indexOf(move.step);
    const state = (stage: number) => (at < stage ? "next" : at > stage ? "done" : "now");
    return [
      {
        label: "Build the disk of the snapshot", state: state(0),
        ...(at === 0 && counted && { percent: Math.floor((done / all) * 100) }),
        detail: at > 0 ? "The disk is ready."
          : `Your VM stays as it is until then.${counted ? ` ${done.toLocaleString("en")} of ${all.toLocaleString("en")} blocks${done < all ? pace(all - done, move.blocksPerMinute) : ""}` : ""}`,
      },
      { label: "Shut down", state: state(1), detail: at === 1 ? "The VM is shutting down." : at > 1 ? "The VM is off." : "Starts by itself when the disk is ready." },
      { label: "Start with the disk of the snapshot", state: state(2), detail: "If it doesn't start, it gets its last disk back." },
    ];
  }
  if (move.staysOnNode) {
    const starting = move.step === "Starting";
    return [
      { label: "Shut down", state: starting ? "done" : "now", detail: starting ? "The VM is off." : "The VM is shutting down." },
      { label: "Start with the new size", state: starting ? "now" : "next", detail: "If it doesn't start, it gets its old size back." },
    ];
  }
  const { blocksThere: there, blocksTotal: total } = move;
  const counted = there != null && !!total;
  const blocks = counted
    ? `${there.toLocaleString("en")} of ${total.toLocaleString("en")} blocks${there < total ? pace(total - there, move.blocksPerMinute) : ""}`
    : null;
  const percent = counted ? Math.floor((there / total) * 100) : undefined;
  const at = ["Copying", "Ready", "Stopping", "LastCopy", "Starting"].indexOf(move.step);
  const state = (from: number, to: number) => (at < from ? "next" : at > to ? "done" : "now");
  return [
    {
      label: "Copy the disk to the new node", state: at === 0 ? "now" : "done",
      ...(at === 0 && { percent }),
      detail: at > 0 ? "The new node has a full copy." : `Your VM keeps running.${blocks ? ` ${blocks}` : ""}`,
    },
    {
      label: "Shut down and copy the last changes", state: state(2, 3),
      ...(move.step === "LastCopy" && { percent }),
      detail: move.step === "Stopping" ? "The VM is shutting down."
        : move.step === "LastCopy" ? `The VM is off.${blocks ? ` ${blocks}` : ""}`
        : at > 3 ? "Everything is there."
        : move.waitForOwner ? "Waits until you press Switch over." : "Starts by itself when the copy is ready.",
    },
    {
      label: "Start on the new node", state: state(4, 4),
      detail: at === 4 ? "The new node builds the disk and starts the VM." : "Your VM is off during these last two steps.",
    },
  ];
}

/** Which nodes the VM can move to under these constraints, with room for it and what it costs there. */
export function useMigrationOptions(api: Api, id: string, constraints: Constraint[], size?: VmSize) {
  const body = useDebounced(JSON.stringify({ constraints, size }), 500);
  return useQuery({
    queryKey: ["migration-options", id, body],
    queryFn: () => api<MigrationOptions>(`/api/vms/${id}/migration/options`, { method: "POST", body }),
    enabled: !!id,
    staleTime: 15_000,
    placeholderData: keepPreviousData,
  });
}

export interface MigrationRequest { constraints: Constraint[]; size: VmSize; nodeId?: string; whenISaySo: boolean }

function useMigrationCall<T>(api: Api, id: string, call: (api: Api, request: T) => Promise<boolean>) {
  const qc = useQueryClient();
  return useMutation<boolean, Error, T>({
    mutationFn: (request) => call(api, request),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["vm", id] }),
  });
}

export const useStartMigration = (api: Api, id: string) =>
  useMigrationCall<MigrationRequest>(api, id, (a, request) =>
    a<boolean>(`/api/vms/${id}/migration`, { method: "POST", body: JSON.stringify(request) }));

export const useSwitchOver = (api: Api, id: string) =>
  useMigrationCall<void>(api, id, (a) => a<boolean>(`/api/vms/${id}/migration/switch`, { method: "POST" }));

export const useCancelMigration = (api: Api, id: string) =>
  useMigrationCall<void>(api, id, (a) => a<boolean>(`/api/vms/${id}/migration`, { method: "DELETE" }));
