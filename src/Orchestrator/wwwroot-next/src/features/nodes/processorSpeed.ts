// What a node's processor delivered in the DeCloud server's own test, next to what the node claims.

export interface ProcessorSpeed {
  claimedCores: number;
  coresDelivered: number;
  measuredAt: string;
}

/** "claims 8 cores, delivers the work of 5.2 of its fastest". */
export function claimAndDelivery(s: ProcessorSpeed): string {
  return `claims ${s.claimedCores} ${s.claimedCores === 1 ? "core" : "cores"}, delivers the work of ${s.coresDelivered} of its fastest`;
}
