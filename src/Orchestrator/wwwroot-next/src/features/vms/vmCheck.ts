import { useMutation } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import { formatSize } from "./fileFormat";
import { normalizeStatus } from "./vmStatus";
import type { VmDetail } from "./useVms";

// "Check this VM": what the VM got when its owner last tested it from inside (VmChecks on the server).

export interface VmCheck {
  checkedAt: string;
  nodeId: string;                         // where the VM was then
  processorPercent: number;               // of what was rented; often more than 100
  processorLow: boolean;
  memoryBytes: number;                    // what the VM sees
  memoryTestedBytes: number;
  memoryBytesPerSecond?: number | null;
  memoryDifferent: boolean;
  memoryLow: boolean;
  rentedMemoryBytes: number;
  diskBytes: number;
  diskWriteBytesPerSecond?: number | null;
  diskReadBytesPerSecond?: number | null;
}

/** Whether to offer it. The server decides. A container shares the node's system, so there is nothing to look at from inside. */
export function canCheck(vm: Pick<VmDetail, "status" | "move" | "spec">): boolean {
  const container = vm.spec.deploymentMode === 1 || vm.spec.deploymentMode === "Container";
  return normalizeStatus(vm.status) === "Running" && !vm.move && !container;
}

/** The line for the VM's terminal. The code is only hexadecimal digits. */
export const checkCommand = (origin: string, code: string, vmId: string) =>
  `curl -fsSL ${origin}/vm-check.sh | sh -s ${origin} ${code} ${vmId}`;

export const processorText = (c: VmCheck) =>
  c.processorPercent >= 100 ? "all you rent, or more" : `${c.processorPercent} % of what you rent`;

export function memoryText(c: VmCheck): string {
  if (c.memoryDifferent) return "gave back wrong data";
  const seen = `${formatSize(c.memoryBytes)} of ${formatSize(c.rentedMemoryBytes)}`;
  return c.memoryBytesPerSecond ? `${seen}, ${formatSize(c.memoryTestedBytes)} tested at ${formatSize(c.memoryBytesPerSecond)}/s` : `${seen}, too little free to test`;
}

export const diskText = (c: VmCheck) =>
  c.diskWriteBytesPerSecond && c.diskReadBytesPerSecond
    ? `writes ${formatSize(c.diskWriteBytesPerSecond)}/s, reads ${formatSize(c.diskReadBytesPerSecond)}/s`
    : "too little free to test";

/** What to do about it, or null when all is well. */
export function advice(c: VmCheck): string | null {
  if (c.memoryDifferent) return "The memory gave back something else than the test had written. Move this VM to another node.";
  const low = [c.processorLow && "processor time", c.memoryLow && "memory"].filter(Boolean).join(" and ");
  return low
    ? `Your VM got clearly less ${low} than you rent. Close other programs in the VM and check again. If it stays low, move the VM to another node.`
    : null;
}

/** A new line. It works once, for 15 minutes. */
export async function newLine(api: Api, id: string): Promise<string> {
  const { code } = await api<{ code: string }>(`/api/vms/${id}/check`, { method: "POST" });
  return checkCommand(window.location.origin, code, id);
}

export const useNewCheck = (api: Api, id: string) =>
  // Called with the time of the last result, to recognise the new one.
  useMutation<{ command: string }, Error, string | null>({
    mutationFn: async () => ({ command: await newLine(api, id) }),
  });
