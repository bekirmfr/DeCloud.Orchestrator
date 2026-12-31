import { keepPreviousData, queryOptions, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import { describeRejection } from "../deploy/constraintNames";
import type { Constraint, TemplateSpec } from "../deploy/deploySubmit";
import { useDebounced } from "../deploy/useDeploy";
import type { AcceptedTerms, NodeTerms } from "../nodes/nodeTerms";
import { useRequireTerms } from "../terms/useTerms";
import type { PagedResult, VmSummary } from "../vms/useVms";

// Several VMs that belong together, with rules between them (SolutionsController).

export type RuleKind = "same-node" | "different-nodes" | "same-country" | "same-region";
export interface SolutionRule { kind: RuleKind; parts: string[] }

/** One VM may reach one port of another, over an encrypted connection of the two. */
export interface SolutionLine { from: string; to: string; port: number; protocol: "tcp" | "udp" }

export interface SolutionPart {
  name: string;
  vmId?: string | null;
  change?: { virtualCpuCores?: number; memoryBytes?: number; diskBytes?: number; constraints?: Constraint[] } | null;
  new?: {
    vmId?: string; templateId?: string; templateVersion?: number;
    spec: TemplateSpec & { acceptedTerms?: AcceptedTerms }; environmentVariables?: Record<string, string>;
    publicPorts?: number[]; // open to the internet by themselves; none unless named
  } | null;
}

export interface SolutionDesign { name: string; parts: SolutionPart[]; rules: SolutionRule[]; lines: SolutionLine[] }
export interface Solution extends SolutionDesign { id: string; revision: number }

export interface PartHealth {
  name: string; vmId?: string | null; vmName?: string | null; status?: number | string | null;
  nodeName?: string | null; problem?: string | null;
  newerVersion?: string | null; // of its template, that it can be upgraded to
}
/** planned: comes with the next apply. leaving: goes with it. */
export type LineState = "planned" | "up" | "down" | "leaving";
export interface LineHealth extends SolutionLine { state: LineState; problem?: string | null; address?: string | null }
export interface SolutionView {
  solution: Solution;
  health: { healthy: boolean; parts: PartHealth[]; brokenRules: string[]; lines: LineHealth[] };
}

export type PartAction = "none" | "create" | "change-rules" | "resize" | "move";
export interface PartCheck {
  name: string; action: PartAction; nodeId?: string | null; nodeName?: string | null; country?: string | null;
  hourlyRate?: number | null; templateFee: number; problems: { reason: string; count: number }[];
}
/** The dry run: what would happen, or what stands in the way. */
export interface SolutionCheck {
  fits: boolean; gaveUp: boolean; parts: PartCheck[]; hourlyRate?: number | null; templateFees?: number | null;
  creditRefusal?: string | null; termsToAccept: NodeTerms[];
}

export interface PartResult { name: string; action: PartAction; vmId?: string | null; password?: string | null; problem?: string | null }

const RULE_TEXT: Record<RuleKind, string> = {
  "same-node": "On the same node",
  "different-nodes": "Each on a node of its own",
  "same-country": "In the same country",
  "same-region": "In the same region",
};
export const describeRule = (rule: SolutionRule) => `${RULE_TEXT[rule.kind]}: ${rule.parts.join(", ")}`;

/** What applying it does to one VM, in words. */
export function describeAction(part: PartCheck): string {
  const node = part.nodeName;
  if (!node) return "would fit by itself"; // nothing is placed unless all of it fits
  switch (part.action) {
    case "create": return `is created on ${node}`;
    case "move": return `moves to ${node}. It is off for some minutes at the end`;
    case "resize": return `gets its new size on ${node}. It is off for a minute or two`;
    case "change-rules": return `stays on ${node} and gets its new rules`;
    default: return `stays on ${node}`;
  }
}

/** Why a VM has no place, for its owner. `rules` are its own, as far as the page knows them. */
export function describeProblem(reason: string, rules: Constraint[] = []): string {
  const found = /^Constraint #(\d+) failed: (.*)$/s.exec(reason);
  if (!found) return reason;
  return rules[Number(found[1])] ? describeRejection(reason, rules) : found[2]!;
}

const LINE_STATE: Record<LineState, string> = {
  planned: "Not set up yet", up: "Connected", down: "Not connected", leaving: "Is removed once you confirm it under \"What is left to do\"",
};
export const describeLineState = (line: LineHealth) => line.problem ?? LINE_STATE[line.state];
export const describePort = (line: SolutionLine) => `port ${line.port}${line.protocol === "udp" ? " (UDP)" : ""}`;

export const hasWork = (check: SolutionCheck) => check.parts.some((p) => p.action !== "none");

/** The solution without one of its VMs and its connections. A rule needs two, so it may go too. */
export const withoutPart = (design: SolutionDesign, name: string): SolutionDesign => ({
  ...design,
  parts: design.parts.filter((p) => p.name !== name),
  rules: design.rules.map((r) => ({ ...r, parts: r.parts.filter((p) => p !== name) })).filter((r) => r.parts.length > 1),
  lines: design.lines.filter((l) => l.from !== name && l.to !== name),
});

const pairName = (first: string, second: string) => `${first.slice(0, 28)} + ${second.slice(0, 28)}`;

/** One running VM connected to ports of another. */
export function connectDesign(
  from: { id: string; name: string }, to: { id: string; name: string }, port: number, protocols: SolutionLine["protocol"][],
): SolutionDesign {
  const [caller, callee] = [from.name.slice(0, 60), to.name.slice(0, 60)];
  return {
    name: pairName(caller, callee),
    parts: [{ name: caller, vmId: from.id }, { name: callee, vmId: to.id }],
    rules: [],
    lines: protocols.map((protocol) => ({ from: caller, to: callee, port, protocol })),
  };
}

/** What a port of a template speaks: "both" is both, and all but udp goes over tcp. */
export const protocolsOf = (protocol?: string | null): SolutionLine["protocol"][] => {
  const p = protocol?.toLowerCase();
  return p === "udp" ? ["udp"] : p === "both" || p === "tcp_and_udp" ? ["tcp", "udp"] : ["tcp"];
};

/** A new VM on the same node as one that runs. */
export function besideDesign(beside: { id: string; name: string }, name: string, made: NonNullable<SolutionPart["new"]>): SolutionDesign {
  const [first, second] = [beside.name.slice(0, 60), name.slice(0, 60)];
  return {
    name: pairName(first, second),
    parts: [{ name: first, vmId: beside.id }, { name: second, new: made }],
    rules: [{ kind: "same-node", parts: [first, second] }],
    lines: [],
  };
}

/** What the owner agrees to: these nodes, for no more than this. By position, as a name may have changed since. */
export const agreedTo = (solution: Solution, check: SolutionCheck) => ({
  revision: solution.revision,
  nodes: Object.fromEntries(solution.parts.map((p, i) => [p.name, check.parts[i]?.nodeId ?? ""])),
  hourlyRate: check.hourlyRate ?? 0,
  templateFees: check.templateFees ?? 0,
});

const post = (body: unknown) => ({ method: "POST", body: JSON.stringify(body) });

export const useSolutions = (api: Api) => useQuery({
  queryKey: ["solutions"], queryFn: () => api<SolutionView[]>("/api/solutions"),
});

/** Those that have this VM. */
export const useSolutionsOfVm = (api: Api, vmId: string) => useQuery({
  queryKey: ["solutions", "of", vmId], queryFn: () => api<SolutionView[]>(`/api/solutions?vmId=${encodeURIComponent(vmId)}`),
  enabled: !!vmId, refetchInterval: 15_000, // as for useSolution
});

export const useSolution = (api: Api, id: string) => useQuery({
  queryKey: ["solutions", id], queryFn: () => api<SolutionView>(`/api/solutions/${id}`),
  // How its VMs do is worked out when asked, and nothing announces a change.
  enabled: !!id, refetchInterval: 15_000,
});

/** The dry run. Null: nothing to ask yet. */
export function useSolutionCheck(api: Api, design: SolutionDesign | null) {
  const body = useDebounced(design && JSON.stringify(design), 500);
  return useQuery({
    queryKey: ["solution-check", body],
    queryFn: () => api<SolutionCheck>("/api/solutions/check", { method: "POST", body: body! }),
    enabled: !!body && !!design, staleTime: 10_000, refetchInterval: 30_000, placeholderData: keepPreviousData,
  });
}

/** All running VMs, to choose one. */
export const runningVms = (api: Api) => queryOptions({
  queryKey: ["vms", "running"],
  // Kept as a page: live status changes update everything under "vms" as pages (useUserRealtime).
  queryFn: () => api<PagedResult<VmSummary>>("/api/vms?page=1&pageSize=500&status=Running"),
  select: (page) => page.items,
});
export const useRunningVms = (api: Api) => useQuery(runningVms(api));

function useReload() {
  const qc = useQueryClient();
  return () => Promise.all([["solutions"], ["solution-check"], ["vms"], ["vm"], ["balance"]]
    .map((queryKey) => qc.invalidateQueries({ queryKey })));
}

export function useSaveSolution(api: Api, id: string) {
  const reload = useReload();
  return useMutation<SolutionView, Error, SolutionDesign & { revision: number }>({
    mutationFn: (design) => api<SolutionView>(`/api/solutions/${id}`, { method: "PUT", body: JSON.stringify(design) }),
    onSettled: reload,
  });
}

export function useDeleteSolution(api: Api) {
  const reload = useReload();
  return useMutation<boolean, Error, string>({
    mutationFn: (id) => api<boolean>(`/api/solutions/${id}`, { method: "DELETE" }),
    onSuccess: reload,
  });
}

const apply = async (api: Api, solution: Solution, check: SolutionCheck) =>
  (await api<{ results: PartResult[] }>(`/api/solutions/${solution.id}/apply`, post(agreedTo(solution, check)))).results;

export function useApplySolution(api: Api) {
  const reload = useReload();
  const requireTerms = useRequireTerms();
  return useMutation<PartResult[], Error, { solution: Solution; check: SolutionCheck }>({
    mutationFn: async ({ solution, check }) => {
      await requireTerms();
      return apply(api, solution, check);
    },
    onSettled: reload,
  });
}

/** Saves a design and does it at once. If nothing could be started, nothing of it is left. */
export function useDeployTogether(api: Api) {
  const reload = useReload();
  const requireTerms = useRequireTerms();
  return useMutation<PartResult[], Error, { design: SolutionDesign; check: SolutionCheck }>({
    mutationFn: async ({ design, check }) => {
      await requireTerms();
      const { solution } = await api<SolutionView>("/api/solutions", post(design));
      try {
        return await apply(api, solution, check);
      } catch (error) {
        await api<boolean>(`/api/solutions/${solution.id}`, { method: "DELETE" }).catch(() => {});
        throw error;
      }
    },
    onSettled: reload,
  });
}
