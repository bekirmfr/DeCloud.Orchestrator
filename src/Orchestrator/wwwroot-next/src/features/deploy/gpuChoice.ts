import type { NodeAdvertisement } from "../nodes/useNodes";
import type { VmTemplate } from "./deploySubmit";

// GpuMode of the server: 0 = None, 1 = Passthrough (a whole card), 2 = Proxied (a shared card).
export const NO_GPU = 0, WHOLE_GPU = 1, SHARED_GPU = 2;

export const GPU_CHOICES: Record<number, string> = {
  [NO_GPU]: "None",
  [WHOLE_GPU]: "Whole card",
  [SHARED_GPU]: "Shared",
};

/** What a shared card starts with when the template names no amount. */
export const DEFAULT_VRAM_GB = 4;

/** Alpine can't load the libraries that connect a VM to a shared card. */
const runsSharedGpu = (imageId?: string) => !imageId?.startsWith("alpine");

/**
 * The graphics card choices for a deployment. A template that comes with a card always gets
 * one: the server gives it the template's when the request has none. Any other VM may have a
 * shared one, if a node that is online shares its card.
 */
export function gpuChoices(
  template: Pick<VmTemplate, "requiresGpu" | "defaultGpuMode"> | undefined,
  nodes: NodeAdvertisement[],
  imageId?: string,
): number[] {
  if (template?.requiresGpu || template?.defaultGpuMode) return [WHOLE_GPU, SHARED_GPU];
  const shared = runsSharedGpu(imageId) && nodes.some((n) => n.capabilities?.supportsProxiedGpu);
  return shared ? [NO_GPU, SHARED_GPU] : [NO_GPU];
}
