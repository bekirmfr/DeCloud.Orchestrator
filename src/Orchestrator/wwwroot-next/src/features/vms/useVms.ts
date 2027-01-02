import type { VmIngressConfig } from "./webAddresses";
import { keepPreviousData, useMutation, useQuery, useQueryClient, type QueryClient, type QueryKey } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import { normalizeStatus, vmActionOrdinal } from "./vmStatus";
import type { ArrivingBlocks, VmMove } from "./migration";
import type { VmCheck } from "./vmCheck";
import type { VmUpgrade, VmUpgradeFailure } from "./upgrade";
import type { VmLogEntry } from "./vmActivity";
import type { Constraint } from "../deploy/deploySubmit";
import type { AcceptedTerms, NodeTerms } from "../nodes/nodeTerms";
import type { VmStatus, VmPowerState, VmAction } from "./vmStatus";

// Server data = TanStack Query. Endpoints GROUNDED against the ORCHESTRATOR
// VmsController (NOT the NodeAgent one): /api/vms.
//   GET  /api/vms?page=&pageSize=  → ApiResponse<PagedResult<VmSummaryDto>>
//   POST /api/vms/{id}/action { action } → ApiResponse<bool>
//   DELETE /api/vms/{id}            → ApiResponse<bool>

export interface VmSpec {
  virtualCpuCores: number;
  memoryBytes: number;
  diskBytes: number;
  replicationFactor?: number;     // copies of the disk kept on other nodes (0 = none)
  gpuMode?: string | number;      // GpuMode enum (0 = None) — already serialized in `spec`
  gpuVramBytes?: number | null;   // its part of a shared card, or the size of a whole one
  qualityTier?: string | number;  // QualityTier enum — already serialized in `spec`
  deploymentMode?: string | number; // DeploymentMode enum (1 = Container: no disk of its own)
  constraints?: Constraint[] | null;
  acceptedTerms?: AcceptedTerms | null; // extra terms of nodes that its owner accepted for it
  sshKeyOnly?: boolean;                  // over SSH only keys log in, no password
}

export interface VmSummary {
  id: string;
  name: string;
  status: VmStatus;
  powerState: VmPowerState;
  nodeId?: string | null;
  nodePublicIp?: string | null;
  spec: VmSpec;
  createdAt: string;
  updatedAt: string;
  templateId?: string | null;
  complianceHold: boolean;
  hourlyRateCrypto?: number;   // per-VM burn (0 until a node is scheduled)
  unpaidStopAt?: string | null; // when it will be stopped because the balance ran out
  isRecovering?: boolean;       // down, and going to be rebuilt from its copy
  move?: VmMove | null;         // set while it is migrated to another node
  upgrade?: VmUpgrade | null;   // set while it is brought to a newer version of its template
  isRestarting?: boolean;       // running, but its restart isn't finished yet
  moveForTermsAt?: string | null; // its node has new terms: when it is moved unless its owner accepts them
}

export interface PagedResult<T> {
  items: T[];
  totalCount: number;
  page: number;
  pageSize: number;
}

export const VMS_PAGE_SIZE = 20;

// ── Detail shapes (GET /api/vms/{id} → ApiResponse<VmDetailResponse>) ──
// VmDetailResponse returns the FULL VirtualMachine + a host-node summary. We type only the
// owner-facing subset the cockpit renders (not reconciler/migration internals).
export interface VmAccessInfo {
  sshHost?: string | null;
  sshPort?: number;
  vncHost?: string | null;
  vncPort?: number;
  consoleWebSocketUrl?: string | null;
}

export interface VmNetworkConfig {
  privateIp?: string | null;
  publicIp?: string | null;
  hostname?: string | null;
  sshJumpHost?: string | null;
  sshJumpPort?: number | null;
}

export interface VmServiceModel {
  name: string;
  port?: number | null;
  protocol?: string | null;
  status: string | number; // ServiceStatus (may serialize numeric — normalize on render)
  statusMessage?: string | null;
}

// How far copying the newest version of the disk has come (null once it is complete).
export interface VmCopyProgress {
  copied: number;
  total: number;
  blocksPerMinute?: number | null; // null: nothing to compare with yet
  holderSilent?: boolean; // a node with copies can't be asked; copied is the last known number
  checkedAt: string;
}

/** Holders: not encrypted, so every node that keeps the copies. */
export type CopyReaders = "Holders" | "Orchestrator" | "OrchestratorAndOwner";

export interface VmDetail {
  replicaShares?: Record<string, number> | null; // the nodes with a whole copy, by id
  id: string;
  ownerId?: string | null;
  name: string;
  status: VmStatus | number;
  powerState: VmPowerState | number;
  statusMessage?: string | null;
  isRecovering?: boolean;
  complianceHold: boolean;
  moveForTermsAt?: string | null; // as in VmSummary
  nodeId?: string | null;
  spec: VmSpec;
  templateId?: string | null;
  templateName?: string | null;
  templateVersion?: string | null;           // the one it was deployed or upgraded to
  networkConfig?: VmNetworkConfig | null;
  accessInfo?: VmAccessInfo | null;
  ingressConfig?: VmIngressConfig | null;
  services?: VmServiceModel[] | null;
  subdomainTier?: string | number;
  createdAt: string;
  updatedAt?: string;
  startedAt?: string | null;
  stoppedAt?: string | null;
  billingInfo?: { unpaidStopAt?: string | null; hourlyRateCrypto?: number } | null;
  move?: VmMove | null;                      // set while it is migrated to another node
  upgrade?: VmUpgrade | null;                // set while it is brought to a newer version of its template
  upgradeFailure?: VmUpgradeFailure | null;  // the last one that failed
  fromSnapshot?: { snapshotId: string; vmId: string } | null; // until a VM made from a snapshot runs
  isRestarting?: boolean;
  lastCheck?: VmCheck | null;                // what its owner's last test from inside found
  messages?: VmLogEntry[] | null;            // its log, oldest first
  copyProgress?: VmCopyProgress | null;
  /** Only while its node gets the disk from a snapshot or a copy. */
  diskBuild?: ArrivingBlocks | null;
  lastLazysyncAt?: string | null;            // when a full copy was last found
  currentManifestBlockCount?: number | null; // blocks of that copy; null = there is none
  copyReaders?: CopyReaders | null;          // who can read that copy; null = not seen yet
}

// GET /api/vms/{id} → HostNodeSummary: only what a tenant may see about the host.
export interface HostNodeSummary {
  id: string;
  name: string;
  country?: string | null;
  countryConfirmed?: boolean;
  region?: string | null;
  terms?: NodeTerms | null;
}

/** Which version of the VM's disk is the newest, and which one its copies hold (0: none is complete). */
export interface CopyVersions {
  newest: number;
  newestSince: string;
  complete: number;
}

export interface VmDetailResponse {
  vm: VmDetail;
  hostNode?: HostNodeSummary | null;
  copies?: CopyVersions | null; // null: no copies, or no version was made yet
}

export function useVm(api: Api, id: string) {
  return useQuery({
    queryKey: ["vm", id],
    queryFn: () => api<VmDetailResponse>(`/api/vms/${id}`),
    enabled: !!id,
    // The copies are counted every few minutes, and no event announces the result. A
    // migration and a restart do announce their steps; this is for when the live connection is down.
    // A new VM may wait for its disk, which is not announced.
    refetchInterval: (query) => {
      const vm = query.state.data?.vm;
      return vm?.move || vm?.upgrade || vm?.isRestarting || (vm && normalizeStatus(vm.status) === "Provisioning") ? 10_000 : vm?.spec.replicationFactor ? 60_000 : false;
    },
  });
}

/** After a change to a VM's ports or domains: reload them, and the VM, whose log has a new line. */
export const reloadVm = (qc: QueryClient, vmId: string, changed: QueryKey) => Promise.all([
  qc.invalidateQueries({ queryKey: changed }),
  qc.invalidateQueries({ queryKey: ["vm", vmId] }),
]);

// Live metrics. GROUNDED: VmMetrics (SignalR-pushed AND persisted as vm.LatestMetrics,
// exposed at GET /api/vms/{id}/metrics → ApiResponse<VmMetrics>, 404 NO_METRICS if none).
// Strategy: REST seeds the last-known snapshot on load (no blank panel); the SignalR
// VmMetricsUpdated handler patches THIS SAME cache key live (see useVmRealtime).
export interface VmMetrics {
  timestamp: string;
  cpuUsagePercent: number;
  memoryUsagePercent: number;
  diskReadBytes: number;
  diskWriteBytes: number;
  networkRxBytes: number;
  networkTxBytes: number;
}

export function useVmMetrics(api: Api, id: string) {
  return useQuery({
    queryKey: ["vm-metrics", id],
    // 404 NO_METRICS is not an error state for the panel — treat "no metrics yet"
    // as null rather than throwing (the node may simply not be reporting yet).
    queryFn: async () => {
      try {
        return await api<VmMetrics>(`/api/vms/${id}/metrics`);
      } catch {
        return null;
      }
    },
    enabled: !!id,
    // Live updates arrive via SignalR; a slow poll is just a safety net.
    refetchInterval: 60_000,
  });
}

export function useVms(api: Api, page: number) {
  return useQuery({
    queryKey: ["vms", page],
    queryFn: () => api<PagedResult<VmSummary>>(`/api/vms?page=${page}&pageSize=${VMS_PAGE_SIZE}`),
    // Keep the current page on screen while the next loads — no flash to empty.
    placeholderData: keepPreviousData,
  });
}

/** Perform a lifecycle action. Server validates the transition (INVALID_ACTION/VM_HELD). */
export function useVmAction(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, action }: { id: string; action: VmAction }) =>
      // Ordinal, not name — VmAction has no string converter server-side.
      api<boolean>(`/api/vms/${id}/action`, {
        method: "POST",
        body: JSON.stringify({ action: vmActionOrdinal(action) }),
      }),
    onSuccess: (_result, { id }) => Promise.all([
      qc.invalidateQueries({ queryKey: ["vms"] }),
      qc.invalidateQueries({ queryKey: ["vm", id] }),
    ]),
  });
}

export function useDeleteVm(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, snapshots }: { id: string; snapshots?: boolean }) =>
      api<boolean>(`/api/vms/${id}${snapshots ? "?snapshots=true" : ""}`, { method: "DELETE" }),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ["vms"] }),
      qc.invalidateQueries({ queryKey: ["deleted-with-snapshots"] }),
    ]),
  });
}
