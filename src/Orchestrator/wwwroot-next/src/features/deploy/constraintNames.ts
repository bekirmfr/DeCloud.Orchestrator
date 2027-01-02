import type { NodeAdvertisement } from "../nodes/useNodes";
import type { Constraint, ConstraintVocabulary } from "./deploySubmit";
import { operatorsForTarget, valueIsList } from "./useDeploy";

// What the constraint builder shows instead of the server's own names, so that nobody
// has to know them by heart: a name for each target, comparisons in words, and the
// values to choose from. The server's vocabulary stays the authority on what exists: a
// target it has and this list doesn't is offered under its own name, with a text field.

export interface Choice { value: string | number | boolean; label: string }

interface TargetName {
  group: string;
  label: string;
  /** The comparisons worth offering, the usual one first. */
  operators: string[];
  /** Fixed values, or what the nodes that are online now have. */
  choices?: Choice[] | ((nodes: NodeAdvertisement[]) => Choice[]);
  /** What "add another" is called, for comparisons with several values. */
  one?: string;
}

const countryNames = new Intl.DisplayNames(["en"], { type: "region", fallback: "code" });

/** "DE" → "Germany". Null for a node that gave no country (ZZ). */
export function countryName(code?: string | null): string | null {
  if (!code || !/^[A-Za-z]{2}$/.test(code) || code.toUpperCase() === "ZZ") return null;
  return countryNames.of(code.toUpperCase()) ?? code;
}

const amounts = (values: number[], unit: string, factor = 1): Choice[] =>
  values.map((v) => ({ value: v * factor, label: `${v}${unit}` }));

const found = (values: (string | null | undefined)[], label: (v: string) => string | null = (v) => v): Choice[] =>
  [...new Set(values)]
    .flatMap((v) => (v && label(v) ? [{ value: v, label: label(v)! }] : []))
    .sort((a, b) => a.label.localeCompare(b.label));

/** "eu-central" → "Eu central"; codes that are not places are left out. */
const placeName = (code: string) =>
  code === "unknown" || code === "default" ? null : code.replace(/^[a-z]{2}\b/, (c) => c.toUpperCase()).replace(/-/g, " ");

/** The server counts where a node is only if its internet address is in the country it declares. */
const confirmed = (nodes: NodeAdvertisement[]) => nodes.filter((n) => n.countryConfirmed);

/** Prices are shown by the month (30 days) as elsewhere, and compared by the hour. */
const HOURS_PER_MONTH = 24 * 30;
const priceLabel = (perMonth: number, per: string) => `${perMonth} credits/month per ${per}`;
const prices = (perMonth: number[], per: string): Choice[] =>
  perMonth.map((v) => ({ value: v / HOURS_PER_MONTH, label: priceLabel(v, per) }));

const YES_NO: Choice[] = [{ value: true, label: "yes" }, { value: false, label: "no" }];
const AT_LEAST = ["gte", "lte"];
const AT_MOST = ["lte", "gte"];
const ONE_OF = ["in", "not_in"];
const INCLUDES = ["contains", "not_contains"];

const JURISDICTIONS: Choice[] = [
  { value: "EU", label: "European Union" }, { value: "EEA", label: "European Economic Area" },
  { value: "Schengen", label: "Schengen area" }, { value: "NATO", label: "NATO" },
  { value: "CouncilOfEurope", label: "Council of Europe" }, { value: "EU-CustomsUnion", label: "EU customs union" },
  { value: "AU", label: "African Union" }, { value: "ASEAN", label: "ASEAN" }, { value: "CIS", label: "CIS" },
  { value: "GCC", label: "GCC" }, { value: "Mercosur", label: "Mercosur" }, { value: "USMCA", label: "USMCA" },
];

/** "CouncilOfEurope" → "Council of Europe". */
export const jurisdictionName = (tag: string) => JURISDICTIONS.find((j) => j.value === tag)?.label ?? tag;

export const TARGET_NAMES: Record<string, TargetName> = {
  "node.locality.country": { group: "Location", label: "Country", operators: ONE_OF, one: "a country",
    choices: (nodes) => found(confirmed(nodes).map((n) => n.country), countryName) },
  "node.locality.region": { group: "Location", label: "Region", operators: ONE_OF, one: "a region",
    choices: (nodes) => found(confirmed(nodes).map((n) => n.region), placeName) },
  "node.locality.zone": { group: "Location", label: "Zone", operators: ONE_OF, one: "a zone",
    choices: (nodes) => found(confirmed(nodes).map((n) => n.zone), placeName) },
  "node.locality.jurisdictionTags": { group: "Location", label: "Member of", operators: INCLUDES,
    choices: JURISDICTIONS },
  "node.cpu.cores": { group: "Hardware", label: "CPU cores of the node", operators: AT_LEAST, choices: amounts([2, 4, 8, 16, 32, 64], "") },
  "node.cpu.architecture": { group: "Hardware", label: "Processor type", operators: ["eq"],
    choices: [{ value: "x86_64", label: "x86-64 (Intel, AMD)" }, { value: "aarch64", label: "ARM 64-bit" }] },
  "node.performance.benchmarkScore": { group: "Hardware", label: "Processor speed score", operators: AT_LEAST, choices: amounts([1000, 1500, 2500, 4000], "") },
  "node.storage.nvme": { group: "Hardware", label: "NVMe storage", operators: ["eq"], choices: YES_NO },
  "node.gpu.present": { group: "GPU", label: "Has a GPU", operators: ["eq"], choices: YES_NO },
  "node.gpu.model": { group: "GPU", label: "GPU model", operators: ONE_OF, one: "a model",
    choices: (nodes) => found(nodes.map((n) => n.capabilities?.gpuModel)) },
  "node.gpu.vramBytes": { group: "GPU", label: "GPU memory", operators: AT_LEAST, choices: amounts([8, 12, 16, 24, 48, 80], " GB", 1024 ** 3) },
  "node.gpu.proxiedAvailable": { group: "GPU", label: "Shared GPU available", operators: ["eq"], choices: YES_NO },
  "node.gpu.passthroughAvailable": { group: "GPU", label: "Whole GPU available", operators: ["eq"], choices: YES_NO },
  "node.price.storage": { group: "Price", label: "Storage price", operators: AT_MOST,
    choices: prices([0.04, 0.06, 0.1, 0.2, 0.5], "GB") },
  "node.price.cpu": { group: "Price", label: "CPU price", operators: AT_MOST, choices: prices([3, 5, 10, 20], "core") },
  "node.price.memory": { group: "Price", label: "Memory price", operators: AT_MOST, choices: prices([1.5, 3, 5, 10], "GB") },
  "node.price.gpu": { group: "Price", label: "GPU memory price", operators: AT_MOST, choices: prices([3, 5, 10, 20], "GB") },
  "node.network.speedMbps": { group: "Network", label: "Network speed", operators: AT_LEAST, choices: amounts([10, 50, 100, 250, 500], " Mbps") },
  "node.network.highBandwidth": { group: "Network", label: "Over 1 Gbps network", operators: ["eq"], choices: YES_NO },
  "node.network.hasPublicIp": { group: "Network", label: "Public IP", operators: ["eq"], choices: YES_NO },
  "node.reputation.uptimePercent": { group: "Reputation", label: "Uptime", operators: AT_LEAST, choices: amounts([90, 95, 99, 99.9], "%") },
  "node.reputation.score": { group: "Reputation", label: "Reputation score", operators: AT_LEAST,
    choices: [0.7, 0.8, 0.9, 0.95].map((v) => ({ value: v, label: v.toFixed(2) })) },
  "node.hasActiveBlockStore": { group: "Other", label: "Keeps copies of VMs", operators: ["eq"], choices: YES_NO },
  "node.platformOwned": { group: "Other", label: "DeCloud's own node", operators: ["eq"], choices: YES_NO },
  "node.tags": { group: "Other", label: "Tags of the node", operators: INCLUDES,
    choices: (nodes) => found(nodes.flatMap((n) => n.tags ?? [])) },
};

const OPERATOR_NAMES: Record<string, string> = {
  eq: "is", neq: "is not", in: "is one of", not_in: "is not one of",
  contains: "includes", not_contains: "does not include",
  contains_all: "includes all of", contains_any: "includes any of", contains_none: "includes none of",
  gte: "is at least", lte: "is at most", gt: "is more than", lt: "is less than",
  adjacent_to: "is next to", same_continent_as: "is on the same continent as", has_jurisdiction_tag: "is a member of",
  starts_with: "starts with", ends_with: "ends with", includes: "contains the text",
};

/**
 * Not offered, but still understood by the server for stored rules: the older name of
 * node.locality.country, a check that every location rule now includes, and the yes or no
 * from before node.network.speedMbps.
 */
const isOutdated = (target: string) =>
  ["node.country", "node.locality.locationMismatch", "node.network.highBandwidth"].includes(target);

export const targetName = (target: string) => TARGET_NAMES[target]?.label ?? target;
export const operatorName = (operator: string) => OPERATOR_NAMES[operator] ?? operator;

/** The targets to pick from by group: those with a name first, in the order above. */
export function targetGroups(vocab: ConstraintVocabulary | undefined): [string, string[]][] {
  const groups = new Map<string, string[]>();
  const add = (group: string, target: string) => groups.set(group, [...(groups.get(group) ?? []), target]);
  for (const [t, name] of Object.entries(TARGET_NAMES)) if (vocab?.targets.includes(t) && !isOutdated(t)) add(name.group, t);
  for (const t of vocab?.targets ?? []) if (!TARGET_NAMES[t] && !isOutdated(t)) add("Other", t);
  return [...groups];
}

/** The comparisons to offer for a target. One that a stored rule already uses stays available. */
export function operatorChoices(vocab: ConstraintVocabulary | undefined, target: string, current = ""): string[] {
  const valid = operatorsForTarget(vocab, target);
  const usual = TARGET_NAMES[target]?.operators.filter((op) => valid.includes(op)) ?? [];
  const offered = usual.length > 0 ? usual : valid;
  return current && !offered.includes(current) ? [...offered, current] : offered;
}

/** The values to offer, or null where only a text field will do. Values in use stay available. */
export function valueChoices(target: string, nodes: NodeAdvertisement[], value: unknown): Choice[] | null {
  const { choices } = TARGET_NAMES[target] ?? {};
  if (!choices) return null;
  const offered = typeof choices === "function" ? choices(nodes) : choices;
  const inUse = (Array.isArray(value) ? value : [value]) as Choice["value"][];
  return [...offered, ...inUse.filter((v) => v !== "" && v != null && !offered.some((c) => c.value === v))
    .map((v) => ({ value: v, label: valueName(target, v) }))];
}

function valueName(target: string, value: unknown): string {
  const { choices } = TARGET_NAMES[target] ?? {};
  const fixed = Array.isArray(choices) ? choices.find((c) => c.value === value)?.label : undefined;
  if (fixed) return fixed;
  if (target === "node.locality.country") return countryName(String(value)) ?? String(value);
  if (target === "node.locality.region" || target === "node.locality.zone") return placeName(String(value)) ?? String(value);
  if (target === "node.gpu.vramBytes") return `${Number(value) / 1024 ** 3} GB`;
  if (target === "node.reputation.uptimePercent") return `${value}%`;
  if (target === "node.network.speedMbps") return `${value} Mbps`;
  if (target.startsWith("node.price."))
    return priceLabel(Number((Number(value) * HOURS_PER_MONTH).toPrecision(3)), target === "node.price.cpu" ? "core" : "GB");
  return value === true ? "yes" : value === false ? "no" : String(value ?? "");
}

export const addAnother = (target: string) => `Add ${TARGET_NAMES[target]?.one ?? "a value"}…`;

/** What a new row starts with: the usual comparison, and its first value if there is only one to set. */
export function freshConstraint(vocab: ConstraintVocabulary | undefined, nodes: NodeAdvertisement[], target: string, operator?: string): Constraint {
  const op = operator ?? operatorChoices(vocab, target)[0] ?? "";
  if (valueIsList(op)) return { target, operator: op, value: [] };
  return { target, operator: op, value: valueChoices(target, nodes, "")?.[0]?.value ?? "" };
}

/**
 * Why the server left a node out, for the constraints that it was sent. It names one of
 * them by its place in the list, and a rule that follows from the VM's own choices by its
 * target; any other reason is already in words.
 */
export function describeRejection(reason: string, sent: Constraint[]): string {
  const place = /^Constraint #(\d+) failed/.exec(reason)?.[1];
  if (place === undefined) {
    if (reason.includes("node.gpu.proxiedAvailable")) return "it has no graphics card to share";
    if (reason.includes("node.gpu.passthroughAvailable")) return "it has no graphics card to give away whole";
    return reason;
  }
  const constraint = sent[Number(place)];
  // The server adds these two itself.
  if (!constraint) return reason.includes("node.platformOwned") ? "earned credits only pay on DeCloud's own nodes" : "another processor type";
  return describeConstraint(constraint) + (reason.endsWith("country is not confirmed") ? " (country not confirmed)" : "");
}

/** "Country is one of Germany, France". */
export function describeConstraint({ target, operator, value }: Constraint): string {
  const values = (Array.isArray(value) ? value : [value]).map((v) => valueName(target, v)).join(", ");
  return `${targetName(target)} ${operatorName(operator)} ${values}`;
}
