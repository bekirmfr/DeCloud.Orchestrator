import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import type { MoveStage } from "./migration";
import type { VmDetail } from "./useVms";

// Bringing a VM to a newer version of its template (VmUpgradeController). How far it is comes with
// the VM itself, as vm.upgrade; the server does every step on its own.

export interface VmUpgrade {
  toVersion: string;
  stage: "Snapshot" | "Scripts" | "Restarting" | "Checking" | "GoingBack";
  report?: { version?: string | null } | null; // what the VM's node said last
}

export interface VmUpgradeFailure { toVersion: string; reason: string; output?: string | null; at: string }

export interface UpgradeVersion {
  number: number;
  version: string;
  publishedAt: string;
  script?: string | null; // runs in the VM; empty: nothing has to change in it; null: the author gave no way
}

export interface UpgradeOffer {
  fromVersion: string;
  versions: UpgradeVersion[]; // those that the VM goes through, the newest last
  refusal?: string | null;
  needsRestart: boolean;      // false: the VM isn't touched
}

/** The things an owner sees happen. Not for going back: the VM's move shows that. */
export function upgradeStages(upgrade: VmUpgrade): MoveStage[] {
  const at = ["Snapshot", "Scripts", "Restarting", "Checking"].indexOf(upgrade.stage);
  const now = upgrade.stage === "Scripts" && upgrade.report?.version;
  return [
    { label: "Take a snapshot of the disk", detail: "Your VM keeps running." },
    { label: "Run the author's steps in the VM", detail: now ? `The step to version ${now} is running.` : "Changes you make in the VM from now on are lost if the upgrade fails." },
    { label: "Restart the VM", detail: "It is off for a moment." },
    { label: "Check that everything in it works", detail: "If not, it gets its old disk back." },
  ].map((stage, i) => ({ ...stage, state: at < i ? "next" : at > i ? "done" : "now" }));
}

export function useUpgradeOffer(api: Api, vm: Pick<VmDetail, "id" | "templateVersion" | "upgrade">, enabled: boolean) {
  return useQuery({
    queryKey: ["vm-upgrade", vm.id, vm.templateVersion],
    queryFn: async () => (await api<UpgradeOffer | undefined>(`/api/vms/${vm.id}/upgrade`)) ?? null, // no data: nothing newer
    enabled: enabled && !vm.upgrade,
    refetchInterval: 60_000,
  });
}

export function useStartUpgrade(api: Api, vmId: string) {
  const qc = useQueryClient();
  return useMutation<boolean, Error, number>({
    mutationFn: (toNumber) => api<boolean>(`/api/vms/${vmId}/upgrade`, { method: "POST", body: JSON.stringify({ toNumber }) }),
    onSettled: () => Promise.all([
      qc.invalidateQueries({ queryKey: ["vm", vmId] }),
      qc.invalidateQueries({ queryKey: ["vms"] }),
      qc.invalidateQueries({ queryKey: ["vm-upgrade", vmId] }),
      qc.invalidateQueries({ queryKey: ["snapshots", vmId] }),
    ]),
  });
}
