import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// Admin enforcement. GROUNDED against AdminComplianceController and
// AdminAbuseController; every endpoint is [Authorize(Roles="Admin")] server-side.
//
// ENUMS ON THE WIRE: BlockSource and CsamScanStatus have no string converter, so
// they arrive (and must be sent) as INTEGERS. AbuseCategory, AbusePriority and
// EnforcementActionType carry the attribute and arrive as names.

export const BLOCK_SOURCES = ["Sanctions (OFAC / SDN)", "Law enforcement", "Cross-platform feed", "Internal"] as const;
export const blockSourceLabel = (s: number) => BLOCK_SOURCES[s] ?? `Source ${s}`;

export interface BlockedWallet {
  id: string;
  walletAddress: string;
  source: number;
  reason: string;
  reference?: string | null;
  addedBy: string;
  addedAt: string;
}

export interface EnforcementAction {
  id: string;
  walletAddress: string;       // "(bulk)" for a bulk import, "" when unknown
  type: string;
  reason: string;
  reference?: string | null;
  actorWallet: string;
  timestamp: string;
  metadata?: Record<string, string> | null;
}

export interface EnforcementResult { affectedVms: number }

const ACTION_LABELS: Record<string, string> = {
  Suspend: "Suspended account",
  Unsuspend: "Lifted suspension",
  Block: "Blocked wallet",
  Unblock: "Removed block",
  TerminateVms: "Cut off nodes",
  SuspendVm: "Held VM",
  ResumeVm: "Lifted VM hold",
  ScanVm: "Ordered hash check",
};
export const actionLabel = (t: string) => ACTION_LABELS[t] ?? t;

export const isWallet = (w: string) => /^0x[a-fA-F0-9]{40}$/.test(w.trim());

/** Split pasted text into addresses. The server silently skips malformed ones, so
 *  we count them here and can tell the admin what was left out. */
export function parseWallets(text: string): { valid: string[]; invalid: string[] } {
  const all = [...new Set(text.split(/[\s,;]+/).filter(Boolean))];
  return { valid: all.filter(isWallet), invalid: all.filter((w) => !isWallet(w)) };
}

const post = (body: unknown) => ({ method: "POST", body: JSON.stringify(body) });
const BASE = "/api/admin/compliance";

const walletQuery = (wallet: string) => (wallet ? `?wallet=${encodeURIComponent(wallet)}` : "");

export function useBlocks(api: Api, wallet: string) {
  return useQuery({
    queryKey: ["admin-compliance", "blocks", wallet],
    queryFn: () => api<BlockedWallet[]>(`${BASE}/blocks${walletQuery(wallet)}`),
  });
}

export function useActions(api: Api, wallet: string) {
  return useQuery({
    queryKey: ["admin-compliance", "actions", wallet],
    queryFn: () => api<EnforcementAction[]>(`${BASE}/actions${walletQuery(wallet)}`),
  });
}

/** Any enforcement changes both the audit log and the history shown on reports. */
function useEnforcement<V, R>(run: (v: V) => Promise<R>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: run,
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ["admin-compliance"] });
      qc.invalidateQueries({ queryKey: ["admin-abuse"] });
    },
  });
}

export const useSuspendAccount = (api: Api) =>
  useEnforcement((v: { wallet: string; reason: string }) => api<EnforcementResult>(`${BASE}/suspend`, post(v)));
export const useUnsuspendAccount = (api: Api) =>
  useEnforcement((v: { wallet: string; reason: string }) => api<EnforcementResult>(`${BASE}/unsuspend`, post(v)));

export const useBlockWallet = (api: Api) =>
  useEnforcement((v: { wallet: string; source: number; reason: string; reference?: string }) => api<boolean>(`${BASE}/block`, post(v)));
export const useUnblockWallet = (api: Api) =>
  useEnforcement((v: { wallet: string; source: number; reason: string }) => api<boolean>(`${BASE}/unblock`, post(v)));
export const useBulkBlock = (api: Api) =>
  useEnforcement((v: { wallets: string[]; source: number; reason: string }) => api<number>(`${BASE}/block/bulk`, post(v)));

export const useHoldVm = (api: Api) =>
  useEnforcement((v: { vmId: string; reason: string; reference?: string }) => api<EnforcementResult>(`${BASE}/suspend-vm`, post(v)));
export const useReleaseVm = (api: Api) =>
  useEnforcement((v: { vmId: string; reason: string }) => api<EnforcementResult>(`${BASE}/resume-vm`, post(v)));
export const useScanVm = (api: Api) =>
  useEnforcement((v: { vmId: string; reference: string; reason: string }) => api<EnforcementResult>(`${BASE}/scan-vm`, post(v)));

// ── Abuse reports ───────────────────────────────────────────────────────────

export interface ScanRecord {
  commandId: string;
  status: number;              // 0 Ordered · 1 Completed · 2 Failed
  outcome: string;             // NotScanned | Clean | Match | Unscannable
  matcher?: string | null;
  error?: string | null;
  orderedAt: string;
  completedAt?: string | null;
}

export interface AbuseReport {
  id: string;
  reference: string;           // ABU-YYYY-NNNNN
  category: string;
  priority: string;            // P0 (most urgent) … P4
  sla: string;
  reportedResource: string;
  targetWallet?: string | null;
  description: string;
  reporterContact?: string | null;
  createdAt: string;
  scanRecords?: ScanRecord[] | null;
}

export interface AbuseQueueItem { report: AbuseReport; targetHistory: EnforcementAction[] }
export type AbuseDecision = "dismiss" | "warn" | "takedown";

const CATEGORY_LABELS: Record<string, string> = {
  Csam: "CSAM",
  MalwareC2: "Malware / C2",
  IllegalMarketplace: "Illegal marketplace",
  Dmca: "Copyright (DMCA)",
  TosViolation: "Terms violation",
  Spam: "Spam",
};
export const categoryLabel = (c: string) => CATEGORY_LABELS[c] ?? c;

/** Reports about a VM name it as "vm:<id>". Anything else has no VM to act on. */
export const reportedVmId = (resource: string) => /^vm:(\S+)$/.exec(resource.trim())?.[1] ?? null;

export type Tone = "ok" | "warn" | "danger" | "neutral";

/** What a hash check really tells us. A check that did not happen must never read
 *  as "clean": only a completed Clean outcome gets the ok tone. */
export function scanSummary(s: ScanRecord): { label: string; tone: Tone } {
  if (s.status === 0) return { label: "Ordered, waiting for the node", tone: "neutral" };
  if (s.status === 2) return { label: `Could not check: ${s.error || "the check did not run"}`, tone: "warn" };
  switch (s.outcome) {
    case "Clean": return { label: "No known match", tone: "ok" };
    case "Match": return { label: "KNOWN MATCH", tone: "danger" };
    case "Unscannable": return { label: "Files could not be read", tone: "warn" };
    default: return { label: "Not checked (no matcher is connected)", tone: "neutral" };
  }
}

export function useAbuseQueue(api: Api) {
  return useQuery({
    queryKey: ["admin-abuse"],
    queryFn: () => api<AbuseQueueItem[]>("/api/admin/abuse"),
  });
}

export const useResolveReport = (api: Api) =>
  useEnforcement((v: { reference: string; action: AbuseDecision; reason: string; targetWallet?: string }) =>
    api<{ affectedVms: number }>(`/api/admin/abuse/${encodeURIComponent(v.reference)}/resolve`,
      post({ action: v.action, reason: v.reason, targetWallet: v.targetWallet })));
