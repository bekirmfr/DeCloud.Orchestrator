// What a node's processor delivered in the DeCloud server's own test, next to what the node claims.

export interface ProcessorSpeed {
  claimedCores: number;
  coresDelivered: number;
  measuredAt: string;
}

/** "does the work of 5.2 cores": of the node's fastest ones, all busy at the same time. */
export function delivered(s: ProcessorSpeed): string {
  return `does the work of ${s.coresDelivered} ${s.coresDelivered === 1 ? "core" : "cores"}`;
}
