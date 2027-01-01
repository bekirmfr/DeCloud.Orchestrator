import type { Constraint } from "./deploySubmit";

// One-click placement choices. Each is an ordinary constraint added to the same
// list as the hand-written ones, so there is no second path to the server.

export interface ConstraintPreset {
  label: string;
  hint: string;
  constraint: Constraint;
}

const PUBLIC_IP: Constraint = { target: "node.network.hasPublicIp", operator: "eq", value: true };

export const CONSTRAINT_PRESETS: ConstraintPreset[] = [
  { label: "EU only", hint: "The node's owner says it is in the EU and its internet address agrees. A strong hint, not a proof.",
    constraint: { target: "node.locality.jurisdictionTags", operator: "contains", value: "EU" } },
  { label: "Has a GPU", hint: "Only picks a node that has a GPU. To give the VM one, choose it under Graphics card.",
    constraint: { target: "node.gpu.present", operator: "eq", value: true } },
  { label: "NVMe storage", hint: "The node has at least one NVMe drive, which is faster for databases.",
    constraint: { target: "node.storage.nvme", operator: "eq", value: true } },
  { label: "Network 50 Mbps or more", hint: "Our server measured at least 50 Mbps to and from the node.",
    constraint: { target: "node.network.speedMbps", operator: "gte", value: 50 } },
  { label: "Uptime 99% or more", hint: "The node was online at least 99% of the last 30 days.",
    constraint: { target: "node.reputation.uptimePercent", operator: "gte", value: 99 } },
  { label: "Top reputation", hint: "Reputation score of 0.90 or more, from uptime and successful VMs. A node that has not hosted a VM yet cannot reach it.",
    constraint: { target: "node.reputation.score", operator: "gte", value: 0.9 } },
  { label: "Public IP", hint: "The node is reachable directly, without a relay.",
    constraint: PUBLIC_IP },
];

export const sameConstraint = (a: Constraint, b: Constraint) =>
  a.target === b.target && a.operator === b.operator && JSON.stringify(a.value) === JSON.stringify(b.value); // a value may be a list

const FAST_BANDWIDTH = 2; // Performance; Unmetered is 3

/**
 * The rule to offer next to a fast bandwidth plan: visitors reach a node without a public address
 * through a relay, whose line it shares with other nodes. Null when there is nothing to offer.
 */
export function publicIpAdvice(bandwidthTier: number, constraints: Constraint[]): Constraint | null {
  return bandwidthTier >= FAST_BANDWIDTH && !constraints.some((c) => c.target === PUBLIC_IP.target) ? PUBLIC_IP : null;
}

/** Add the preset's constraint, or take it out if it is already there. */
export function togglePreset(value: Constraint[], preset: Constraint): Constraint[] {
  return value.some((c) => sameConstraint(c, preset))
    ? value.filter((c) => !sameConstraint(c, preset))
    : [...value, preset];
}

/** A row still being filled in would be refused by the server, so it is left out
 *  of the node count until it is complete. */
export function isComplete(c: Constraint): boolean {
  return !!c.target && !!c.operator && c.value !== "" && !(Array.isArray(c.value) && c.value.length === 0);
}
