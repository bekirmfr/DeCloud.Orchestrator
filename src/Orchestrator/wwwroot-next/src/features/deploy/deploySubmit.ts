import type { Api } from "../../api/client";
import type { AcceptedTerms, NodeTerms } from "../nodes/nodeTerms";

// The ONE deploy submission path, ported from the legacy deploy-submit.js
// ("if you find yourself copying the fetch into a new form, stop"). Any deploy
// UI (one-click, customize) builds its payload and hands it here. GROUNDED
// against MarketplaceController + deploy-submit.js.

// ── Legacy types (grounded) ──────────────────────────────────────────────
export interface TemplateSpec {
  virtualCpuCores: number;
  memoryBytes: number;
  diskBytes: number;
  imageId?: string;
  gpuMode?: number;
  gpuVramBytes?: number;
  requiresGpu?: boolean;
  qualityTier?: number;
  bandwidthTier?: number;
  replicationFactor?: number;
  constraints?: Constraint[];
}

/** A scheduling constraint: hard AND-filter over candidate nodes. Value type
 *  depends on (target type, operator) — scalar or list; the server validates. */
export interface Constraint {
  target: string;
  operator: string;
  value: unknown;
}

/** POST /api/vms/scheduling/preview — how many online nodes pass the constraints
 *  and can run the tier. Free capacity counts only when the request has the VM's spec. */
export interface SchedulingPreview {
  totalOnline: number;
  eligible: number;
  rejectionReasons: { count: number; reason: string }[];
  termsToAccept: NodeTerms[];         // of the nodes that only their extra terms leave out
}

/** GET /api/vms/constraint-vocabulary — drives the builder so targets/operators
 *  are never hardcoded client-side. operatorTargetTypes maps each operator to
 *  the value-type names it accepts, matching server validation exactly. */
export interface ConstraintVocabulary {
  targets: string[];
  targetTypes: Record<string, string>;              // target → "String" | "Numeric" | "Boolean" | "StringList"
  operators: string[];
  operatorTargetTypes: Record<string, string[]>;    // operator → accepted type names
}

export interface ServiceCheck {
  strategy: number;          // CheckStrategy: 0=TcpPort, 1=HttpGet, 2=ExecCommand
  httpPath?: string;         // for HttpGet
  execCommand?: string;      // for ExecCommand (via qemu-guest-agent)
  timeoutSeconds?: number;   // default 300
  livenessCheck?: boolean;   // periodic re-check after Ready
}

export interface TemplatePort {
  port: number;
  protocol: string;
  description?: string;
  isPublic?: boolean;
  readinessCheck?: ServiceCheck;
}

export interface TemplateArtifact {
  id: string;
  name: string;
  type: number;              // ArtifactType 0..5
  description?: string;
  architecture?: string | null; // null=any, "amd64", "arm64"
  sourceUrl?: string;        // https URL, or a data: URI for inline
  sha256?: string;           // required for external; server computes for inline
  content?: string;          // raw text; server wraps as data:{contentType};base64,…
  contentType?: string;
  sizeBytes?: number;
}

export interface VmTemplate {
  id: string;
  slug: string;
  name: string;
  description?: string;
  longDescription?: string;
  category?: string;
  iconUrl?: string;
  minimumSpec?: TemplateSpec | null;
  recommendedSpec?: TemplateSpec | null;
  authorId?: string;
  pricingModel?: string | number;   // "Free" | "PerDeploy", by name or number
  templatePrice?: number;
  estimatedCostPerHour?: number;
  requiresGpu?: boolean;
  defaultGpuMode?: number;
  // Forwarded explicitly when a customSpec is sent: the server applies these
  // template defaults ONLY when customSpec is null (BuildVmRequestFromTemplateAsync),
  // so customising without them silently downgrades bandwidth/GPU.
  defaultBandwidthTier?: number;
  variables?: TemplateVariable[];
  status?: string | number;
  // ── authoring fields (present on the full VmTemplate; My Templates + edit) ──
  version?: string;
  tags?: string[];
  authorName?: string;
  authorRevenueWallet?: string;
  license?: string;
  sourceUrl?: string;
  gpuRequirement?: string;
  containerImage?: string;
  cloudInitTemplate?: string;
  roleCloudInit?: string;
  defaultEnvironmentVariables?: Record<string, string>;
  exposedPorts?: TemplatePort[];
  artifacts?: TemplateArtifact[];
  defaultAccessUrl?: string;
  defaultUsername?: string;
  useGeneratedPassword?: boolean;
  visibility?: string | number;
  updatedAt?: string;
  parentTemplateId?: string | null; // of a new version that is not published yet: the template it is for
  upgradeScript?: string | null;    // brings running VMs of the version before to this one; empty: nothing has to change in them; null: no way
  upgradesFromAnyVersion?: boolean; // that works from every older version: the scripts in between are skipped
}

export interface TemplateVariable {
  name: string;
  description?: string;
  defaultValue?: string;
  required?: boolean;
  // VariableKind ("Static" | "Dynamic") — resolution TIMING, not a user/platform
  // flag. Platform-vs-user is NOT this field: a variable is platform-managed if
  // its name is a resolver key from GET /api/marketplace/platform-variables, and
  // user-facing (must be collected at deploy) only if it has no resolver.
  kind?: string | number;
  // WatcherScope (Noop|Reload|Restart) — Dynamic-only reaction when the value
  // changes at runtime. Ignored for statics.
  scope?: string | number;
  // Override the resolver key used to look up the value; defaults to name.
  resolverKey?: string;
}

export interface VmImage {
  id: string;
  name: string;
  description?: string;
  osFamily?: string;   // "linux" | "windows" — server orders the list by this
  osName?: string;     // "ubuntu", "debian", …
  version?: string;
}

export interface DeployPayload {
  vmName: string;
  environmentVariables?: Record<string, string>;
  customSpec?: TemplateSpec | null;   // omit/null → server uses RecommendedSpec
  nodeId?: string;                    // pin the VM to a specific node (DeployTemplateRequest.NodeId)
  acceptedTerms?: AcceptedTerms;      // extra terms of nodes; without them only nodes that have none
  sshKeyOnly?: boolean;               // over SSH only the account's keys log in
}

// CreateVmResponse (positional record on the wire → camelCase fields).
export interface DeployResult {
  vmId: string;
  status?: string | number;
  message?: string;
  error?: string;
  password?: string;            // present on success for generated-password templates
}

/**
 * Resolve a template by slug OR id. The deploy endpoint takes IDs only
 * (GetTemplateByIdAsync); GET /templates/{slugOrId} accepts both — so a slug
 * costs one extra GET. Returns the template doc.
 */
export async function resolveTemplate(api: Api, slugOrId: string): Promise<VmTemplate> {
  return api<VmTemplate>(`/api/marketplace/templates/${encodeURIComponent(slugOrId)}`);
}

/** Public VM image catalogue. GET /api/system/images (AllowAnonymous), already
 *  ordered by OsFamily then Name and filtered to IsPublic on the server. */
export async function fetchImages(api: Api): Promise<VmImage[]> {
  return api<VmImage[]>("/api/system/images");
}

// Resolver keys the platform fills automatically. A template Static variable is
// user-facing (must be collected at deploy) only if its resolverKey/name is NOT
// in `static` here; dynamics are always platform-resolved.
export interface PlatformVariables {
  static: string[];
  dynamic: string[];
}
export async function fetchPlatformVariables(api: Api): Promise<PlatformVariables> {
  return api<PlatformVariables>("/api/marketplace/platform-variables");
}

/** Scheduling-constraint vocabulary. GET /api/vms/constraint-vocabulary. */
export async function fetchConstraintVocabulary(api: Api): Promise<ConstraintVocabulary> {
  return api<ConstraintVocabulary>("/api/vms/constraint-vocabulary");
}

/** Whether a VM of this template gets the account's SSH keys. Older templates bring a setup of their own without them. */
export function takesSshKeys(template: VmTemplate): boolean {
  return !!template.variables?.some((v) => v.name === "SSH_AUTHORIZED_KEYS_BLOCK");
}

/** Submit a template deploy. POST /api/marketplace/templates/{id}/deploy. */
export async function submitTemplateDeploy(
  api: Api,
  templateId: string,
  payload: DeployPayload
): Promise<DeployResult> {
  return api<DeployResult>(`/api/marketplace/templates/${templateId}/deploy`, {
    method: "POST",
    body: JSON.stringify({
      vmName: payload.vmName,
      environmentVariables: payload.environmentVariables || {},
      customSpec: payload.customSpec ?? null,
      nodeId: payload.nodeId ?? null,
      acceptedTerms: payload.acceptedTerms ?? null,
      sshKeyOnly: payload.sshKeyOnly ?? false,
    }),
  });
}

/**
 * Should the one-time password be revealed? Ported VERBATIM from the legacy
 * afterDeploySuccess sniff: reveal only for the format of VM passwords
 * (groups with '-', no '_'). System/other formats are not surfaced.
 */
export function shouldRevealPassword(password: string | undefined): password is string {
  return !!password && !password.includes("_") && password.includes("-");
}
