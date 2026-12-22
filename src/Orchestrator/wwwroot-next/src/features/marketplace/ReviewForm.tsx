import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { useMyReview, useReviewProof, useSubmitReview } from "./useMarketplace";

// Write a review. The server accepts one per wallet, and only from someone who has
// a VM made from this template, so the form shows only when both hold.

const muted = { color: "var(--text-secondary)", fontSize: "var(--text-sm)" } as const;

export function ReviewForm({ templateId }: { templateId: string }) {
  const { api } = useAuth();
  const mine = useMyReview(api, templateId);
  const proof = useReviewProof(api, templateId, mine.data === null);
  const submit = useSubmitReview(api, templateId);
  const [rating, setRating] = useState(0);
  const [comment, setComment] = useState("");

  if (mine.data) return <p style={muted}>You have reviewed this template. Thank you.</p>;
  if (proof.data === null) return <p style={muted}>You can write a review once you have a VM made from this template.</p>;
  if (!proof.data) return null;   // still loading, or the check failed: reviews stay readable
  const vmId = proof.data;

  return (
    <form className="card" style={{ padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-3)" }}
      onSubmit={(e) => { e.preventDefault(); submit.mutate({ vmId, rating, comment: comment.trim() }); }}>
      <strong>Write a review</strong>
      <div role="radiogroup" aria-label="Rating" style={{ display: "flex", gap: 4 }}>
        {[1, 2, 3, 4, 5].map((n) => (
          <button key={n} type="button" role="radio" aria-checked={rating === n} aria-label={`${n} star${n === 1 ? "" : "s"}`} onClick={() => setRating(n)}
            style={{ background: "none", border: "none", cursor: "pointer", padding: 4, fontSize: 26, lineHeight: 1, color: n <= rating ? "var(--warning)" : "var(--border-strong)" }}>★</button>
        ))}
      </div>
      <label className="field">
        <span>Comment (optional)</span>
        <textarea rows={3} maxLength={2000} value={comment} onChange={(e) => setComment(e.target.value)} />
      </label>
      {submit.isError && <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{(submit.error as { message?: string }).message || "Couldn't send the review."}</p>}
      <button className="btn-primary" type="submit" disabled={rating === 0 || submit.isPending} style={{ alignSelf: "start" }}>
        {submit.isPending ? "Sending…" : "Submit review"}
      </button>
    </form>
  );
}
