import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import { copyKeyOwner } from "../../auth/copyKey";
import { ENCRYPTION_MESSAGE } from "../../auth/walletCrypto";
import { normalizeStatus, type VmStatus } from "./vmStatus";

// The copies of a VM's disk are encrypted. DeCloud can open them, and the owner's wallet too once
// it gave its lock. The wallet is only needed if DeCloud's own key was lost.

type SignMessage = (message: string) => Promise<string>;

const toBase64 = (bytes: Uint8Array) => btoa(String.fromCharCode(...bytes));
const fromBase64 = (text: string) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));

/** Nodes lock the copies of all of this owner's VMs for the wallet too, from now on. */
export const giveLock = (api: Api, signature: string) =>
  api<boolean>("/api/user/me/copy-public-key", {
    method: "PUT",
    body: JSON.stringify({ publicKey: toBase64(copyKeyOwner(signature).publicKey) }),
  });

/** A new VM from a snapshot opens blocks that were locked for the VM that the snapshot is of. */
interface LockedVm { id: string; fromSnapshot?: { vmId: string } | null }

/** Opens what the VM's new node waits for. Only the opened keys leave the browser. */
export async function openCopies(api: Api, vm: LockedVm, locks: string[], signMessage: SignMessage): Promise<void> {
  const owner = copyKeyOwner(await signMessage(ENCRYPTION_MESSAGE));
  for (const lock of locks) {
    let key: Uint8Array;
    try {
      key = owner.open(fromBase64(lock), vm.fromSnapshot?.vmId ?? vm.id);
    } catch {
      throw new Error("This wallet can't open the copies. Use the one that the VM belongs to.");
    }
    await api<boolean>(`/api/vms/${vm.id}/copy-key`, { method: "POST", body: JSON.stringify({ key: toBase64(key) }) });
  }
}

/** The locks that a VM's rebuild waits for. A VM that runs or is off isn't being rebuilt. */
export function useWaitingLocks(api: Api, vm: { id: string; status: VmStatus | number }) {
  const status = normalizeStatus(vm.status);
  return useQuery({
    queryKey: ["copy-locks", vm.id],
    queryFn: () => api<string[]>(`/api/vms/${vm.id}/copy-key`),
    enabled: status !== "Running" && status !== "Stopped",
    refetchInterval: 10_000,
  });
}

export function useGiveLock(api: Api, signMessage: SignMessage) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: async () => giveLock(api, await signMessage(ENCRYPTION_MESSAGE)),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["profile"] }),
  });
}

export function useOpenCopies(api: Api, vm: LockedVm, signMessage: SignMessage) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (locks: string[]) => openCopies(api, vm, locks, signMessage),
    onSettled: () => qc.invalidateQueries({ queryKey: ["copy-locks", vm.id] }),
  });
}
