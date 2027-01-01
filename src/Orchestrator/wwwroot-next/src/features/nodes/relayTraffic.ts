import { mbps, type NetworkSpeed } from "./networkSpeed";

// What a relay carries for the nodes behind it. The server asks every relay once a minute.

export interface RelayTraffic {
  bitsPerSecond: number;
  measuredAt: string;
  busiestNodeId?: string | null;
  busiestBitsPerSecond: number;
  hours: { hour: string; bitsPerSecond: number }[]; // the busiest minute of each of the last 24 hours
}

export interface RelayInfo {
  currentLoad?: number;
  maxCapacity?: number;
  traffic?: RelayTraffic | null;
}

const STALE_MS = 5 * 60_000;

/** "Relay: 2 of 50 seats, 38 Mbps now on a line of 534 Mbps, 210 Mbps at most in 24 hours, busiest node MSI (30 Mbps)" */
export function relayLine(relay: RelayInfo, line: NetworkSpeed | null | undefined, nameOf: (id: string) => string, now = Date.now()): string {
  const parts = [`Relay: ${relay.currentLoad ?? 0} of ${relay.maxCapacity ?? 0} seats`];
  const t = relay.traffic;
  if (!t || now - new Date(t.measuredAt).getTime() > STALE_MS) return [...parts, "traffic not measured lately"].join(", ");
  parts.push(`${mbps(t.bitsPerSecond)} now${line ? ` on a line of ${mbps(line.slowerBitsPerSecond)}` : ""}`);
  parts.push(`${mbps(Math.max(0, ...t.hours.map((h) => h.bitsPerSecond)))} at most in 24 hours`);
  if (t.busiestNodeId) parts.push(`busiest node ${nameOf(t.busiestNodeId)} (${mbps(t.busiestBitsPerSecond)})`);
  return parts.join(", ");
}
