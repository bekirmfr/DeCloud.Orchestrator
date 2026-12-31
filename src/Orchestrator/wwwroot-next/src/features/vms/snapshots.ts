import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import type { CopyReaders, VmCopyProgress } from "./useVms";
import { copySpeed, timeLeft } from "./vmCopies";

// Snapshots that an owner takes of a VM (VmSnapshotsController): paid for, kept until they are
// deleted, also when the VM is. Not to be mixed up with the copies of its newest disk (vmCopies.ts).

export interface Snapshot {
  id: string;
  name: string;
  state: "Taking" | "Copying" | "Ready" | "Failed";
  error?: string | null;
  createdAt: string;
  takenAt?: string | null;
  blocks: number;                 // different blocks of 1 MB
  copies: number;
  copiesNow: number;
  progress?: VmCopyProgress | null;
  readers: CopyReaders;
  perHour: number;                // without the blocks that the VM's copies or older snapshots have
  mostPerHour: number;            // once nothing else has any of its blocks
  deletedOn?: string | null;      // if there is no credit until then
  keptUntil?: string | null;      // from before an upgrade: it is deleted by itself then
}

export interface Snapshots {
  snapshots: Snapshot[];
  perBlockHour: number;
  expectedBlocks?: number | null; // what one taken now would have at most
  mostBlocks: number;             // with a full disk
  newVmFee: number;               // once, to the author of the VM's template
}

export const COPIES = [1, 3, 5] as const;

/** The most that a snapshot taken now can cost in an hour. */
export const mostForNew = (s: Snapshots, copies: number) => (s.expectedBlocks ?? s.mostBlocks) * copies * s.perBlockHour;

/** What a row says next to the name. */
export function snapshotState(s: Snapshot): string {
  switch (s.state) {
    case "Taking": return "being taken";
    case "Copying": return "being copied";
    case "Failed": return "not taken";
    default: return new Date(s.takenAt ?? s.createdAt).toLocaleDateString();
  }
}

/** How far an unfinished one is; null while there is nothing to count. */
export function snapshotProgress(s: Snapshot): { text: string; percent: number } | null {
  const p = s.progress;
  if (!p?.total || (s.state !== "Taking" && s.state !== "Copying")) return null;
  const blocks = `${p.copied.toLocaleString("en")} of ${p.total.toLocaleString("en")} blocks`;
  const pace = p.blocksPerMinute == null || p.copied >= p.total ? "" : ` · ${copySpeed(p.blocksPerMinute)} · ${timeLeft(p.total - p.copied, p.blocksPerMinute)} left`;
  return { text: blocks + pace, percent: Math.floor((p.copied / p.total) * 100) };
}

export const isUnfinished = (s: Snapshot) => s.state === "Taking" || s.state === "Copying";

const key = (vmId: string) => ["snapshots", vmId];

export function useSnapshots(api: Api, vmId: string, enabled: boolean) {
  return useQuery<Snapshots, Error>({
    queryKey: key(vmId),
    queryFn: () => api<Snapshots>(`/api/vms/${vmId}/snapshots`),
    enabled,
    retry: false,
    refetchInterval: (query) => (query.state.data?.snapshots.some(isUnfinished) ? 5_000 : 60_000),
  });
}

function useSnapshotCall<T, R>(vmId: string, call: (request: T) => Promise<R>) {
  const qc = useQueryClient();
  return useMutation<R, Error, T>({
    mutationFn: call,
    onSettled: () => Promise.all([
      qc.invalidateQueries({ queryKey: key(vmId) }),
      qc.invalidateQueries({ queryKey: ["vm", vmId] }),
      qc.invalidateQueries({ queryKey: ["vms"] }),
    ]),
  });
}

export const useTakeSnapshot = (api: Api, vmId: string) =>
  useSnapshotCall(vmId, (request: { name: string; copies: number }) =>
    api<string>(`/api/vms/${vmId}/snapshots`, { method: "POST", body: JSON.stringify(request) }));

export const useDeleteSnapshot = (api: Api, vmId: string) =>
  useSnapshotCall(vmId, (id: string) => api<boolean>(`/api/vms/${vmId}/snapshots/${id}`, { method: "DELETE" }));

export const useGoBack = (api: Api, vmId: string) =>
  useSnapshotCall(vmId, (id: string) => api<boolean>(`/api/vms/${vmId}/snapshots/${id}/go-back`, { method: "POST" }));

/** Answers the id of the new VM. */
export const useVmFromSnapshot = (api: Api, vmId: string) =>
  useSnapshotCall(vmId, ({ id, name }: { id: string; name: string }) =>
    api<string>(`/api/vms/${vmId}/snapshots/${id}/vm`, { method: "POST", body: JSON.stringify({ name }) }));

export interface DeletedVm { id: string; name: string; snapshots: number }

export const useDeletedVmsWithSnapshots = (api: Api) =>
  useQuery({ queryKey: ["deleted-with-snapshots"], queryFn: () => api<DeletedVm[]>("/api/vms/deleted-with-snapshots") });
