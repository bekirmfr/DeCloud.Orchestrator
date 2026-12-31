import { keepPreviousData, useMutation, useQuery } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import type { Api } from "../../api/client";
import { useRequireTerms } from "../terms/useTerms";
// Balance and runway are shared money concepts — the dashboard is their other
// consumer, so they live in features/billing rather than being owned by deploy.
export { useBalance, runwayDays } from "../billing/useBalance";
import {
  resolveTemplate, submitTemplateDeploy, fetchImages, fetchConstraintVocabulary, fetchPlatformVariables,
  type VmTemplate, type DeployPayload, type DeployResult,
  type Constraint, type ConstraintVocabulary, type SchedulingPreview, type TemplateSpec,
} from "./deploySubmit";
import { cores } from "../vms/VmSpec";
import type { BalanceResponse } from "../billing/useBalance";
import { enumNum } from "../templates/templateForm";

export function useTemplate(api: Api, slugOrId: string) {
  return useQuery({
    queryKey: ["template", slugOrId],
    queryFn: () => resolveTemplate(api, slugOrId),
    enabled: !!slugOrId,
  });
}

/** Public VM image catalogue (for the OS selector). Rarely changes within a
 *  session, so cache it. Only needed for OS-agnostic templates. */
export function useImages(api: Api) {
  return useQuery({
    queryKey: ["system-images"],
    queryFn: () => fetchImages(api),
    staleTime: 5 * 60_000,
  });
}

export function usePlatformVariables(api: Api) {
  return useQuery({
    queryKey: ["platform-variables"],
    queryFn: () => fetchPlatformVariables(api),
    staleTime: 5 * 60_000,
  });
}

/** Scheduling-constraint vocabulary (targets, types, operators, and per-operator
 *  accepted types). Static within a session — cache it hard. */
export function useConstraintVocabulary(api: Api) {
  return useQuery({
    queryKey: ["constraint-vocabulary"],
    queryFn: () => fetchConstraintVocabulary(api),
    staleTime: 30 * 60_000,
  });
}

/** The graphics card a VM gets, for a count without its whole spec. */
export type GpuNeed = Pick<TemplateSpec, "gpuMode" | "gpuVramBytes">;

/** Count the online nodes that satisfy the constraints and can run the tier, and that
 *  have room when the VM's size is given. Every call runs the scheduler over all online nodes, so changes are settled first. */
export function useSchedulingPreview(api: Api, constraints: Constraint[], qualityTier: number, spec?: Partial<TemplateSpec>, enabled = true, gpu?: GpuNeed) {
  const body = useDebounced(JSON.stringify({ constraints, qualityTier: String(qualityTier), spec, ...gpu }), 500);
  return useQuery({
    queryKey: ["scheduling-preview", body],
    queryFn: () => api<SchedulingPreview>("/api/vms/scheduling/preview", { method: "POST", body }),
    enabled,
    staleTime: 30_000,
    placeholderData: keepPreviousData,
  });
}

/** Every deploy path goes through here, so this is the one place that makes sure
 *  the terms are accepted before the request is sent. */
export function useDeploy(api: Api) {
  const requireTerms = useRequireTerms();
  return useMutation<DeployResult, Error, { templateId: string; payload: DeployPayload }>({
    mutationFn: async ({ templateId, payload }) => {
      await requireTerms();
      return submitTemplateDeploy(api, templateId, payload);
    },
  });
}

/**
 * The template's one-time fee for this user, in credits. Same rule as the server
 * (SettleTemplateFeeAsync): only "Per deploy" templates have one, and an author
 * never pays for their own. A Free template can still carry an old price.
 */
export function templateFee(
  template: Pick<VmTemplate, "pricingModel" | "templatePrice" | "authorId">,
  userId?: string,
): number {
  if (enumNum(template.pricingModel, 0) !== 1) return 0;
  if (userId && template.authorId === userId) return 0;
  return Math.max(0, template.templatePrice ?? 0);
}

/**
 * The credits needed before this can be deployed: enough for the hours the server asks
 * for, at the price of everything the user runs with this VM included, plus the one-time
 * fee. The server decides (CreditLimit, INSUFFICIENT_BALANCE), at the price of the node
 * it chose; this only says it before the click. Undefined while something isn't known.
 */
export function creditNeeded(
  balance: Pick<BalanceResponse, "hourlyBurnRate" | "minimumHours"> | undefined,
  price: Pick<PriceCalculation, "hourlyTotal" | "replicationCost"> | undefined,
  fee = 0,
): number | undefined {
  if (!balance || !price) return undefined;
  // Copies are charged once they are stored, so they are not in a new VM's price yet.
  const perHour = balance.hourlyBurnRate + price.hourlyTotal - price.replicationCost;
  return perHour * balance.minimumHours + fee;
}

/**
 * Validate a customised spec against the template's MinimumSpec. UX pre-check —
 * the server merges MinimumSpec floors and rejects a too-low QualityTier with
 * TIER_TOO_LOW regardless. Returns human-readable messages, empty when valid.
 */
export function specFloorErrors(
  spec: { virtualCpuCores: number; memoryBytes: number; diskBytes: number },
  minimum?: { virtualCpuCores?: number; memoryBytes?: number; diskBytes?: number } | null
): string[] {
  if (!minimum) return [];
  const gb = (b: number) => Math.round(b / 1024 ** 3);
  const errors: string[] = [];
  if (minimum.virtualCpuCores && spec.virtualCpuCores < minimum.virtualCpuCores)
    errors.push(`This template needs at least ${cores(minimum.virtualCpuCores)}.`);
  if (minimum.memoryBytes && spec.memoryBytes < minimum.memoryBytes)
    errors.push(`This template needs at least ${gb(minimum.memoryBytes)} GB of memory.`);
  if (minimum.diskBytes && spec.diskBytes < minimum.diskBytes)
    errors.push(`This template needs at least ${gb(minimum.diskBytes)} GB of disk.`);
  return errors;
}

// ── Tier vocabularies (GROUNDED against DeCloud.Shared.Enums) ──────────────
//
// QualityTier values run INVERSE to quality: Guaranteed=0 (best) … Burstable=3
// (worst). The C# enum carries an explicit warning against raw </> comparison
// and centralises it in QualityTierComparison.MeetsFloor. This is the mirror of
// that — the ONE place the inversion is encoded on the client.
//
// Deliberately NO price multipliers here. The legacy UI hardcodes
// (2.5/1.0/0.6/0.4) which matches neither SchedulingConfig (0.5/0.7/1.0) nor the
// live node's TierCapabilities (tier 0 = 1.8). Porting those constants would port
// a bug; tiers are described by CPU ratio, which is stable and grounded.
export const QUALITY_TIERS: Record<number, string> = {
  0: "Guaranteed — dedicated, 1:1 CPU",
  1: "Standard — 1.6:1 CPU",
  2: "Balanced — 2.7:1 CPU",
  3: "Burstable — best effort, 4:1 CPU",
};

// BandwidthTier is NOT inverted: 0=Basic (lowest) … 3=Unmetered (highest).
export const BANDWIDTH_TIERS: Record<number, string> = {
  0: "Basic — up to 10 Mbps",
  1: "Standard — up to 50 Mbps",
  2: "Performance — up to 200 Mbps",
  3: "Unmetered",
};

// Replication factor — the allowed set is GROUNDED against VmService: tenant VMs
// accept exactly {0, 1, 3, 5}; any other value clamps to 3. 0 is ephemeral (no
// disk replication — data is lost if the host node goes offline); ≥1 keeps that
// many copies across nodes and is billed per copy (storageCost × factor).
export const REPLICATION_VALUES = [0, 1, 3, 5] as const;
export const REPLICATION_FACTORS: Record<number, string> = {
  0: "Ephemeral — no replication",
  1: "1 copy",
  3: "3 copies",
  5: "5 copies",
};

// Per-selector help ("description cards" — DESIGN §281 parity: the info the
// legacy Customize modal showed under each selector). Copy explains the
// *tradeoff*, not the label (the select options already carry ratios/speeds).
// Grounded against the tier semantics above. Keyed by Customize control; the
// completeness test asserts every control has a hint, so a future field can't
// ship without one.
export const CUSTOMIZE_HINTS = {
  cpu: "Virtual CPU cores — more helps parallel workloads.",
  memory: "RAM available to the VM.",
  disk: "Persistent disk size for the root volume.",
  replication: "Copies of the VM's disk kept across nodes. Ephemeral is cheapest but data is lost if its node goes offline; more copies survive failures and cost more (each at the storage price of the node that keeps it).",
  os: "Base operating system image. Templates that need a specific OS pin it; otherwise leave Recommended default and the platform picks a content-verified image.",
  tier: "How CPU is shared: Guaranteed dedicates a core (most consistent, priciest); higher tiers pack more VMs per core for less. Limited to this template's minimum.",
  bandwidth: "The most the VM may use; higher tiers cost more and Unmetered has no limit. The node's own line, which its VMs share, can be slower.",
  gpu: "For AI and other work that uses an NVIDIA graphics card. Shared: other VMs use the same card, but not your part of its memory.",
  gpuMemory: "The most the VM may use. 0.4 GB of it goes to the sharing itself, so 6 GB leaves 5.6 GB for your programs. An AI chat model of 8 billion parameters needs about 7 GB. If you install Ollama, its installer says that it finds no GPU. It uses the card anyway.",
} as const;

/** Shown before deploying a VM with copies: the only VMs that can end up on another node by themselves. */
export const NEW_NODE_PRICES =
  "If this VM's node fails, the VM starts again on another node from its copy. From then on you pay that node's prices, " +
  "which can be higher or lower. The nodes that keep the copies can change too, each at its own storage price. " +
  "To set a limit, add a price under Scheduling constraints in Customize resources. By deploying you accept this.";

export type CustomizeField = keyof typeof CUSTOMIZE_HINTS;

/**
 * OS-image precedence. A template that PINS an image has OS-specific cloud-init;
 * that pin wins over any user choice — overriding it would break the template's
 * setup. Otherwise the user's pick. Empty → undefined, so the caller omits
 * imageId and the server applies PlatformDefaults.DefaultImageId (VmService's
 * final fallback for tenant VMs), which makes "no choice" safe even in customize
 * mode where template defaults are otherwise not re-applied.
 */
export function resolveImageId(pinned?: string, chosen?: string): string | undefined {
  return pinned || chosen || undefined;
}

// ── Constraint-builder helpers (data-driven from the vocabulary) ────────────

/** Operators valid for a target — filtered by the target's value type using the
 *  server-provided operatorTargetTypes, so the offered set matches validation
 *  exactly and never mirrors the compatibility rules client-side. */
export function operatorsForTarget(vocab: ConstraintVocabulary | undefined, target: string): string[] {
  if (!vocab || !target) return [];
  const type = vocab.targetTypes[target];
  if (!type) return [];
  return vocab.operators.filter((op) => (vocab.operatorTargetTypes[op] ?? []).includes(type));
}

// The one operator semantic the vocabulary does NOT carry: value arity. These
// operators take a LIST value; the rest take a scalar. Stable, standard set —
// and only chooses the input widget; the server validates the actual value, so
// a wrong guess surfaces as a validation error, never silent corruption.
const LIST_OPERATORS = new Set(["in", "not_in", "contains_all", "contains_any", "contains_none"]);
export function valueIsList(operator: string): boolean {
  return LIST_OPERATORS.has(operator);
}

/** Scalar input kind for a target's value type. */
export function scalarKindForType(targetType?: string): "number" | "boolean" | "text" {
  if (targetType === "Numeric") return "number";
  if (targetType === "Boolean") return "boolean";
  return "text";
}

/** Category segment for grouping targets in the picker: node.<group>.… */
export function constraintTargetGroup(target: string): string {
  return target.split(".")[1] ?? "other";
}

/**
 * Quality tiers at least as good as the template's floor. Because higher quality
 * is a LOWER value, that is `tier <= floor` — mirroring MeetsFloor in C#.
 * Undefined floor defaults to Standard(1), as the legacy deploy modal does.
 */
export function allowedQualityTiers(minimumTier?: number | null): number[] {
  const floor = minimumTier ?? 1;
  return [0, 1, 2, 3].filter((t) => t <= floor);
}

/**
 * Bandwidth tiers at or above the template's declared MINIMUM. Not inverted, so
 * a plain `>=`. Undefined means the template declares no bandwidth requirement,
 * so every tier is offered.
 *
 * NOTE: pass minimumSpec.bandwidthTier, NOT defaultBandwidthTier. The legacy
 * modal conflates the two (`template.defaultBandwidthTier ?? 3`), which makes a
 * template that DEFAULTS to Unmetered impossible to downgrade — the default
 * becomes an accidental floor and the dropdown collapses to one option. A
 * default seeds the initial selection; a minimum constrains the choices.
 */
export function allowedBandwidthTiers(minimumTier?: number | null): number[] {
  const floor = minimumTier ?? 0;
  return [0, 1, 2, 3].filter((t) => t >= floor);
}

// ── Live price estimate ───────────────────────────────────────────────────
// POST /api/system/pricing/calculate (AllowAnonymous), body = VmSpec.
// Delegates to HourlyRateCalculator — the SAME formula that stamps
// VmBillingInfo.HourlyRateCrypto at scheduling time. We do NOT reimplement the
// formula client-side: the legacy modal does, which is how a client copy drifts
// from what billing actually charges.
//
// Rates are platform DEFAULTS (the endpoint passes nodePricing: null). Real
// billing on a node with operator-set rates can be higher — never below floor.
export interface PriceCalculation {
  cpuCost: number;
  memoryCost: number;
  storageCost: number;
  gpuCost: number;
  bandwidthCost: number;
  replicationCost: number;
  hourlyTotal: number;
  dailyTotal: number;
  monthlyTotal: number;
  currency: string;
}

/** `specJson` is a pre-serialised VmSpec — it doubles as the cache key and body. */
export function usePriceEstimate(api: Api, specJson: string | null) {
  return useQuery({
    queryKey: ["price-estimate", specJson],
    queryFn: () =>
      api<PriceCalculation>("/api/system/pricing/calculate", {
        method: "POST",
        body: specJson!,
      }),
    enabled: !!specJson,
    staleTime: 5 * 60_000,
    // Keep the last figure on screen while a new one is fetched — the number
    // shifting is fine, blanking on every keystroke is not.
    placeholderData: keepPreviousData,
  });
}

/** Settle a rapidly-changing value before it drives a request. */
export function useDebounced<T>(value: T, ms = 400): T {
  const [settled, setSettled] = useState(value);
  useEffect(() => {
    const t = setTimeout(() => setSettled(value), ms);
    return () => clearTimeout(t);
  }, [value, ms]);
  return settled;
}

export type { VmTemplate };
