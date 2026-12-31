import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";
import { normalizeStatus } from "./vmStatus";
import type { VmDetail } from "./useVms";

// The image of a VM that its owner can download (VmExportController). The VM's node makes
// and keeps it, so this is the node's answer.

export interface VmExport {
  state: "None" | "Preparing" | "Ready" | "Failed";
  error?: string | null;         // why it failed
  sizeBytes: number;             // the rest only when it is ready
  sha256?: string | null;
  createdAt?: string | null;
  expiresAt?: string | null;
  macAddress?: string | null;
}

/** Whether to offer it. The server decides. A container has no disk of its own. */
export function canExport(vm: Pick<VmDetail, "status" | "complianceHold" | "move" | "spec" | "upgrade">): boolean {
  const container = vm.spec.deploymentMode === 1 || vm.spec.deploymentMode === "Container";
  const status = normalizeStatus(vm.status);
  return (status === "Running" || status === "Stopped") && !vm.complianceHold && !vm.move && !vm.upgrade && !container;
}

/** The node runs a release that can't export yet. */
export const isUnsupported = (error: unknown) => (error as AppError | null)?.status === 501;

/** One word for the shell, whatever is in it. */
const inShell = (text: string) => `'${text.replace(/'/g, `'\\''`)}'`;

/** For VirtualBox and VMware, which don't open a qcow2 file themselves. */
export const convertCommand = (name: string, to: "vdi" | "vmdk") =>
  `qemu-img convert -O ${to} ${inShell(`${name}.qcow2`)} ${inShell(`${name}.${to}`)}`;

/** Goes on with a file that is partly there. */
export const resumeCommand = (name: string, url: string) => `curl -C - -o ${inShell(`${name}.qcow2`)} ${inShell(url)}`;

const key = (id: string) => ["vm-export", id];

export function useVmExport(api: Api, id: string, enabled: boolean) {
  return useQuery<VmExport, Error>({
    queryKey: key(id),
    queryFn: () => api<VmExport>(`/api/vms/${id}/export`),
    enabled,
    retry: false,
    refetchInterval: (query) => (query.state.data?.state === "Preparing" ? 5_000 : false),
  });
}

function useExportCall(api: Api, id: string, method: "POST" | "DELETE") {
  const qc = useQueryClient();
  return useMutation<VmExport, Error, void>({
    mutationFn: () => api<VmExport>(`/api/vms/${id}/export`, { method }),
    onSuccess: (answer) => qc.setQueryData(key(id), answer),
  });
}

export const useStartExport = (api: Api, id: string) => useExportCall(api, id, "POST");
export const useDeleteExport = (api: Api, id: string) => useExportCall(api, id, "DELETE");

/** A new address for the image, good for a day. */
export const useExportLink = (api: Api, id: string) =>
  useMutation<string, Error, void>({
    mutationFn: async () => new URL((await api<{ url: string }>(`/api/vms/${id}/export/link`, { method: "POST" })).url, window.location.origin).href,
  });
