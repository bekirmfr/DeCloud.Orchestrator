import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import type { AppError } from "../../api/errors";
import { inviteLink } from "../earn/invite";
import { useClaimsToReview, useDecide, type ClaimToReview } from "../earn/useEarn";

// Posts and content that customers sent in for credits, oldest first.

const muted = { margin: 0, color: "var(--text-secondary)", fontSize: "var(--text-sm)", overflowWrap: "anywhere" } as const;

function ClaimCard({ claim: c }: { claim: ClaimToReview }) {
  const { api } = useAuth();
  const decide = useDecide(api);
  const [reason, setReason] = useState("");
  return (
    <article className="card" style={{ padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-3)" }}>
      <strong>{c.kind === "Share" ? "Post on X" : "Content"} · {c.credits} credits</strong>
      <a href={c.url} target="_blank" rel="noopener noreferrer" style={{ color: "var(--text-accent)", overflowWrap: "anywhere" }}>{c.url}</a>
      <p style={muted}><span className="mono">{c.wallet}</span> · {new Date(c.sentAt).toLocaleString()}</p>
      {c.kind === "Share" && <p style={muted}>The post is theirs if it holds this link: <span className="mono">{inviteLink(c.code)}</span>. It must also say "#ad".</p>}
      <div style={{ display: "flex", gap: "var(--space-2)", flexWrap: "wrap" }}>
        <button className="btn-primary" disabled={decide.isPending} onClick={() => decide.mutate({ id: c.id })}>Approve</button>
        <input type="text" maxLength={300} value={reason} onChange={(e) => setReason(e.target.value)} placeholder="Why not? The customer reads this." aria-label="Reason for refusing" style={{ flex: "1 1 240px", minWidth: 0 }} />
        <button className="btn-ghost" disabled={decide.isPending || !reason.trim()} onClick={() => decide.mutate({ id: c.id, reason: reason.trim() })}>Refuse</button>
      </div>
      {decide.error && <p role="alert" style={{ ...muted, color: "var(--danger)" }}>{(decide.error as AppError).message}</p>}
    </article>
  );
}

export function AdminRewardsPage() {
  const { api } = useAuth();
  const { data, error } = useClaimsToReview(api);
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 900 }}>
      <div>
        <h1 style={{ margin: 0 }}>Posts for credits</h1>
        <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>{data?.length ? `${data.length} waiting, oldest first.` : data ? "Nothing waits." : "Loading…"}</p>
      </div>
      {error && <p role="alert" style={{ color: "var(--danger)" }}>{(error as AppError).message}</p>}
      {data?.map((c) => <ClaimCard key={c.id + c.sentAt} claim={c} />)}
    </div>
  );
}
