import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import { resolveTemplate, type VmTemplate } from "../deploy/deploySubmit";
import { useAuth } from "../../auth/AuthProvider";
import { canAccessAdmin } from "../../app/guards";
import { useRequireTerms, type RequireTerms } from "../terms/useTerms";
import { artifactChanges, toPayload, type TemplateForm } from "./templateForm";

interface MutationResult { template: VmTemplate; warnings: string[] }

// Template authoring (Phase 5). The author's own templates across the lifecycle
// (Draft → PendingReview → Published / Rejected / Archived). GET returns full
// VmTemplate rows so the list can show status + basics.

export function useMyTemplates(api: Api) {
  return useQuery({
    queryKey: ["my-templates"],
    queryFn: () => api<VmTemplate[]>("/api/marketplace/templates/my"),
  });
}

/** Community authors must have accepted the terms to create or publish. Admin
 *  templates are the platform's own content, which the server exempts. */
function useRequireAuthorTerms(): RequireTerms {
  const { session } = useAuth();
  const requireTerms = useRequireTerms();
  const user = session.kind === "authenticated" || session.kind === "uncertain" ? session.user : null;
  return canAccessAdmin(user) ? async () => {} : requireTerms;
}

export function useDeleteTemplate(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (templateId: string) =>
      api<unknown>(`/api/marketplace/templates/${templateId}`, { method: "DELETE" }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["my-templates"] }),
  });
}

// ── Lifecycle (slice 3) ──────────────────────────────────────────────────
// All three take no body and return the updated VmTemplate. Transitions are
// enforced server-side (409 INVALID_OPERATION on a wrong-status call).

// Draft/Rejected → submit for review (community → PendingReview, else Published).
export function usePublishTemplate(api: Api) {
  const qc = useQueryClient();
  const requireTerms = useRequireAuthorTerms();
  return useMutation({
    mutationFn: async (templateId: string) => {
      await requireTerms();
      return api<VmTemplate>(`/api/marketplace/templates/${templateId}/publish`, { method: "PATCH" });
    },
    onSuccess: () => qc.invalidateQueries({ queryKey: ["my-templates"] }),
  });
}

// PendingReview → back to Draft.
export function useCancelReview(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (templateId: string) =>
      api<VmTemplate>(`/api/marketplace/templates/${templateId}/cancel-review`, { method: "POST" }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["my-templates"] }),
  });
}

// Published (community) → new Draft revision (a new template row to edit).
export function useReviseTemplate(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (templateId: string) =>
      api<VmTemplate>(`/api/marketplace/templates/${templateId}/revise`, { method: "POST" }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["my-templates"] }),
  });
}

export function useCreateTemplate(api: Api) {
  const qc = useQueryClient();
  const requireTerms = useRequireAuthorTerms();
  return useMutation({
    mutationFn: async (form: TemplateForm) => {
      await requireTerms();
      return api<MutationResult>("/api/marketplace/templates/create", { method: "POST", body: JSON.stringify(toPayload(form)) });
    },
    onSuccess: () => qc.invalidateQueries({ queryKey: ["my-templates"] }),
  });
}

export function useUpdateTemplate(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    // Edit PUTs the FULL VmTemplate: overlay the form fields onto the loaded row,
    // deep-merging specs so VmSpec sub-fields the form doesn't expose (constraints,
    // quality tier, …) survive the edit.
    //
    // Artifacts go through their own endpoints: the server ignores the ones in the
    // PUT body. They are saved first, compared with what the server holds now.
    mutationFn: async ({ loaded, form }: { loaded: VmTemplate; form: TemplateForm }) => {
      const base = `/api/marketplace/templates/${loaded.id}/artifacts`;
      const current = await resolveTemplate(api, loaded.id);
      const changes = artifactChanges(current.artifacts ?? [], form.artifacts);
      for (const id of changes.remove) await api(`${base}/${id}`, { method: "DELETE" });
      for (const u of changes.update) await api(`${base}/${u.id}`, { method: "PUT", body: JSON.stringify(u.body) });
      for (const body of changes.add) await api(base, { method: "POST", body: JSON.stringify(body) });

      const p = toPayload(form);
      const merged = {
        ...loaded, ...p,
        artifacts: loaded.artifacts,
        recommendedSpec: { ...(loaded.recommendedSpec ?? {}), ...(p.recommendedSpec as object) },
        minimumSpec: { ...(loaded.minimumSpec ?? {}), ...(p.minimumSpec as object) },
      };
      return api<MutationResult>(`/api/marketplace/templates/${loaded.id}`, { method: "PUT", body: JSON.stringify(merged) });
    },
    // The edit form prefills once from the cached template, so that must be fresh.
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ["my-templates"] }),
      qc.invalidateQueries({ queryKey: ["template"] }),
    ]),
  });
}

// TemplateStatus may serialize as a string ("Draft") or its numeric ordinal
// (Draft=0, Published=1, Archived=2, PendingReview=3, Rejected=4) — normalize both.
const STATUS: Record<string, { label: string; tone: string }> = {
  draft: { label: "Draft", tone: "var(--text-secondary)" },
  published: { label: "Published", tone: "var(--success)" },
  archived: { label: "Archived", tone: "var(--text-tertiary)" },
  pendingreview: { label: "In review", tone: "var(--warning)" },
  rejected: { label: "Rejected", tone: "var(--danger)" },
};
const NUM: Record<number, string> = { 0: "draft", 1: "published", 2: "archived", 3: "pendingreview", 4: "rejected" };

export function templateStatus(status?: string | number): { label: string; tone: string } {
    const key = typeof status === "number" ? (NUM[status] ?? "") : String(status ?? "").toLowerCase();
  return STATUS[key] ?? { label: String(status ?? "—"), tone: "var(--text-secondary)" };
}


// TemplateStatus as a number regardless of wire form (int or name), for driving
// which lifecycle actions apply. -1 = unknown.
const KEY_TO_NUM: Record<string, number> = { draft: 0, published: 1, archived: 2, pendingreview: 3, rejected: 4 };
export function statusNum(status?: string | number): number {
  if (typeof status === "number") return status;
  return KEY_TO_NUM[String(status ?? "").toLowerCase()] ?? -1;
}

// ── Admin review queue (slice 4) ─────────────────────────────────────────
// Admin-only (server enforces [Authorize(Roles="Admin")]). Approve/reject
// require the template to be PendingReview (409 INVALID_OPERATION otherwise);
// reject requires a non-empty reason (surfaced to the author as RejectionReason).

export function usePendingTemplates(api: Api) {
  return useQuery({
    queryKey: ["pending-templates"],
    queryFn: () => api<VmTemplate[]>("/api/marketplace/templates/pending"),
  });
}

export function useApproveTemplate(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    // With the time of what the admin saw: the server refuses if the template changed since.
    mutationFn: ({ id, updatedAt }: VmTemplate) =>
      api<VmTemplate>(`/api/marketplace/templates/${id}/approve`, { method: "POST", body: JSON.stringify({ updatedAt }) }),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ["pending-templates"] });
      qc.invalidateQueries({ queryKey: ["my-templates"] });
      qc.invalidateQueries({ queryKey: ["template"] }); // after a refusal to see it as it is now, otherwise for the next review
    },
  });
}

export function useRejectTemplate(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ templateId, reason }: { templateId: string; reason: string }) =>
      api<VmTemplate>(`/api/marketplace/templates/${templateId}/reject`, { method: "POST", body: JSON.stringify({ reason }) }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ["pending-templates"] });
      qc.invalidateQueries({ queryKey: ["my-templates"] });
    },
  });
}

// ── Per-template earnings (from the settlement ledger) ────────────────────
// GET /templates/my/earnings → { templateId: { net, gross, deploys } }. Net is
// the author's cut after the platform fee (the truthful "you earned"); gross is
// what deployers paid. Computed server-side from settled template-fee records.
export interface TemplateEarnings {
  net: number;
  gross: number;
  deploys: number;
}

export function useMyTemplateEarnings(api: Api) {
  return useQuery({
    queryKey: ["my-template-earnings"],
    queryFn: () => api<Record<string, TemplateEarnings>>("/api/marketplace/templates/my/earnings"),
  });
}
