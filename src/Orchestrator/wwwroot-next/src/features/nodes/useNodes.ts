import type { NetworkSpeed } from "./networkSpeed";
import type { RelayInfo } from "./relayTraffic";
import type { ProcessorSpeed } from "./processorSpeed";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import { sameAddress } from "../../auth/deriveStatus";
import type { NodeTerms } from "./nodeTerms";

// Phase 5 · Nodes. Two user-facing views over the node fleet:
//   • My nodes  — GET /api/nodes (whole fleet) filtered to the caller's wallet.
//                 No dedicated "my nodes" endpoint exists; Node.walletAddress is
//                 the owner key, matched case-insensitively (checksum vs lower).
//   • Search    — GET /api/nodes/search → NodeAdvertisement (public marketplace
//                 view), with region / GPU / online / sort filters.

export interface NodeResources {
  computePoints?: number;
  memoryBytes?: number;
  storageBytes?: number;
  gpuVramBytes?: number;
}

export interface NodeLocalityInfo {
  region?: string;
  country?: string;
  zone?: string;
  jurisdictionTags?: string[];
  countryConfirmed?: boolean;      // the node's internet address is in that country too
  ipDerivedCountry?: string | null; // where that address is, if known
}

// Subset of the backend Node model we actually render (owner-facing).
export interface OrchNode {
  id: string;
  name: string;
  walletAddress: string;
  description?: string;
  status?: string | number;        // NodeStatus
  isSchedulingReady?: boolean;
  publicIp?: string;
  agentPort?: number;
  agentVersion?: string;
  systemVmUpdatesWaiting?: string[]; // roles, owner and admin only
  architecture?: string;
  registeredAt?: string;
  lastHeartbeat?: string;
  uptimePercentage?: number;
  totalVmsHosted?: number;
  successfulVmCompletions?: number;
  pendingPayout?: number;
  totalEarned?: number;
  totalResources?: NodeResources;
  usedResources?: NodeResources;
  allocatedResources?: NodeResources; // what the node offers, never more than the total
  freeResources?: NodeResources;      // what a new VM can still get of it
  reservedResources?: NodeResources;
  networkSpeed?: NetworkSpeed | null;
  runningVms?: number;             // customers' VMs that share the line now
  processorSpeed?: ProcessorSpeed | null;
  cpuModel?: string;
  gpuModel?: string | null;
  terms?: NodeTerms | null;        // on top of DeCloud's own; null = none
  vmsWithoutTerms?: number;        // VMs on it whose owners haven't accepted them; owner only
  lowVmChecks?: number;            // VMs there whose owners found less than they rent; admin only
  locality?: NodeLocalityInfo;
  isBehindCgnat?: boolean;
  tags?: string[];
  // Role participation — presence (non-null) is what we render; shapes live in Shared.
  relayInfo?: RelayInfo | null;
  dhtInfo?: unknown;
  blockStoreInfo?: unknown;
}

export interface NodeCapabilities {
  hasGpu?: boolean;
  gpuModel?: string | null;
  gpuCount?: number | null;
  supportsProxiedGpu?: boolean;    // a card that several VMs can share
  cpuCores?: number;
  cpuModel?: string;
  hasNvmeStorage?: boolean;
  networkSpeed?: NetworkSpeed | null;
  processorSpeed?: ProcessorSpeed | null;
}

// Public marketplace advertisement returned by /search.
export interface NodeAdvertisement {
  nodeId: string;
  operatorName?: string;
  description?: string;
  region?: string;
  zone?: string;
  country?: string;
  countryConfirmed?: boolean;
  tags?: string[];
  capabilities?: NodeCapabilities;
  uptimePercentage?: number;
  totalVmsHosted?: number;
  runningVms?: number;
  successfulVmCompletions?: number;
  registeredAt?: string;
  isOnline?: boolean;
  schedulingReady?: boolean;
}

// NodeStatus: Offline=0, Online=1, Maintenance=2, Draining=3, Suspended=4.
const STATUS: Record<string, { label: string; tone: string }> = {
  offline: { label: "Offline", tone: "var(--text-tertiary)" },
  online: { label: "Online", tone: "var(--success)" },
  maintenance: { label: "Maintenance", tone: "var(--warning)" },
  draining: { label: "Draining", tone: "var(--warning)" },
  suspended: { label: "Suspended", tone: "var(--danger)" },
};
const NUM: Record<number, string> = { 0: "offline", 1: "online", 2: "maintenance", 3: "draining", 4: "suspended" };

/**
 * What to show for a node. An online node whose operator logged it out is in
 * maintenance: its VMs keep running, but it takes no new ones.
 */
export function nodeStatus(status?: string | number, takesVms?: boolean): { label: string; tone: string } {
  let key = typeof status === "number" ? (NUM[status] ?? "") : String(status ?? "").toLowerCase();
  if (key === "online" && takesVms === false) key = "maintenance";
  return STATUS[key] ?? { label: String(status ?? "—"), tone: "var(--text-secondary)" };
}

/** "12s ago", "3h ago". */
export function ago(iso?: string): string {
  if (!iso) return "—";
  const s = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 90) return `${Math.round(s)}s ago`;
  if (s < 5400) return `${Math.round(s / 60)}m ago`;
  if (s < 129600) return `${Math.round(s / 3600)}h ago`;
  return `${Math.round(s / 86400)}d ago`;
}

const ROLE_NAMES: Record<string, string> = { relay: "Relay", dht: "DHT", blockstore: "Block store" };

/** The system VMs with a newer version ready, such as "Relay, DHT", or "" when there are none. */
export function updatesWaiting(n: OrchNode): string {
  return (n.systemVmUpdatesWaiting ?? []).map((role) => ROLE_NAMES[role] ?? role).join(", ");
}

export function useMyNodes(api: Api, wallet?: string) {
  return useQuery({
    queryKey: ["nodes", "all"],
    queryFn: () => api<OrchNode[]>("/api/nodes"),
    select: (all) => (wallet ? all.filter((n) => sameAddress(n.walletAddress, wallet)) : []),
    enabled: !!wallet,
  });
}

// Single node detail — GET /api/nodes/{id} returns the full Node ([Authorize]).
export function useNode(api: Api, id: string) {
  return useQuery({
    queryKey: ["node", id],
    queryFn: () => api<OrchNode>(`/api/nodes/${id}`),
    enabled: !!id,
  });
}

/** The owner says what customers must accept on this node. */
export function useSetNodeTerms(api: Api, id: string) {
  const qc = useQueryClient();
  return useMutation<OrchNode, Error, NodeTerms>({
    mutationFn: (terms) => api<OrchNode>(`/api/nodes/${id}/terms`, { method: "PUT", body: JSON.stringify(terms) }),
    onSuccess: (node) => qc.setQueryData(["node", id], node),
  });
}

// ── Admin (slice 3) ──────────────────────────────────────────────────────
// Whole fleet, unfiltered. Shares the ["nodes","all"] fetch with useMyNodes
// (which applies a wallet-filter select over the same cached array).
export function useAllNodes(api: Api) {
  return useQuery({
    queryKey: ["nodes", "all"],
    queryFn: () => api<OrchNode[]>("/api/nodes"),
  });
}

// Hard-remove a node. DELETE /api/nodes/{id} is [Authorize(Roles="Admin")].
// (Deregister is node-self only — it checks a node_id JWT claim — so it is not
// an admin action and isn't exposed here.)
export function useRemoveNode(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (nodeId: string) => api<unknown>(`/api/nodes/${nodeId}`, { method: "DELETE" }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["nodes"] }),
  });
}

export interface NodeSearchCriteria {
  region: string;
  requiresGpu: boolean;
  onlineOnly: boolean;
  sortBy: string;         // uptime | vms | registered
}

export const SORT_OPTIONS: [string, string][] = [
  ["uptime", "Uptime"],
  ["vms", "VMs hosted"],
  ["registered", "Newest"],
];

export function useNodeSearch(api: Api, c: NodeSearchCriteria, enabled: boolean) {
  return useQuery({
    queryKey: ["nodes", "search", c],
    queryFn: () => {
      const qs = new URLSearchParams();
      if (c.region.trim()) qs.set("region", c.region.trim());
      if (c.requiresGpu) qs.set("requiresGpu", "true");
      if (c.onlineOnly) qs.set("onlineOnly", "true");
      qs.set("sortBy", c.sortBy);
      return api<NodeAdvertisement[]>(`/api/nodes/search?${qs.toString()}`);
    },
    enabled,
  });
}

/** The nodes that are online now, for choosing among what they have (countries, GPU models…). */
export function useOnlineNodes(api: Api): NodeAdvertisement[] {
  const { data } = useNodeSearch(api, ONLINE_NODES, true);
  return data ?? NO_NODES;
}
const ONLINE_NODES: NodeSearchCriteria = { region: "", requiresGpu: false, onlineOnly: true, sortBy: "uptime" };
const NO_NODES: NodeAdvertisement[] = [];

// Per-node earnings from the settlement ledger (NodeShare of usage), for the
// caller's OWN nodes: { nodeId: { pending, settled, total } }. The node
// document's PendingPayout/TotalEarned are never written — this is the real
// source (mirrors the template /my/earnings endpoint).
export interface NodeEarnings { pending: number; settled: number; total: number }

export function useMyNodeEarnings(api: Api) {
    return useQuery({
        queryKey: ["my-node-earnings"],
        queryFn: () => api<Record<string, NodeEarnings>>("/api/nodes/my/earnings"),
    });
}
