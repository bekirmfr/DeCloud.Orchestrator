// The speed of the line between a node and the DeCloud server, measured by the server.

export interface NetworkSpeed {
  downloadBitsPerSecond: number;
  uploadBitsPerSecond: number;
  slowerBitsPerSecond: number;
  measuredAt: string;
}

/** "4.2 Mbps", "94 Mbps". */
export function mbps(bitsPerSecond: number): string {
  const value = bitsPerSecond / 1e6;
  return `${value < 10 ? Number(value.toFixed(1)) : Math.round(value)} Mbps`;
}

/** How crowded the line is, so that nobody takes its speed for the VM's own. */
export function sharedBy(vms: number | undefined): string {
  if (vms == null) return "";
  return vms === 0 ? "no other VM uses it now" : vms === 1 ? "shared with 1 other VM" : `shared with ${vms} other VMs`;
}

// BandwidthTier: the most that the node limits a VM to. Unmetered (3) has none.
const TIER_MBPS: Record<number, number> = { 0: 10, 1: 50, 2: 200 };

/** What to say when a VM's bandwidth plan is more than the node was measured to have; else null. */
export function slowerThanPlan(speed: NetworkSpeed | null | undefined, bandwidthTier: number): string | null {
  const plan = TIER_MBPS[bandwidthTier];
  if (!speed || !plan || speed.slowerBitsPerSecond >= plan * 1e6) return null;
  return `This node is slower than the VM's bandwidth plan of up to ${plan} Mbps. It was measured at ` +
    `${mbps(speed.downloadBitsPerSecond)} down and ${mbps(speed.uploadBitsPerSecond)} up.`;
}
