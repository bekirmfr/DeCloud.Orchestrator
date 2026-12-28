import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { useMyReview, useSubmitReview, type MarketplaceReview } from "./useMarketplace";

// My review of a template. The server decides who may write one and says why not;
// there is one per wallet, which can be changed.

const muted = { color: "var(--text-secondary)", fontSize: "var(--text-sm)" } as const;

export function ReviewForm({ templateId }: { templateId: string }) {
  const { api } = useAuth();
  const { data: mine } = useMyReview(api, templateId);
  const [changing, setChanging] = useState(false);

  if (!mine) return null;   // still loading, or the check failed: reviews stay readable
  if (mine.refusal) return <p style={muted}>{mine.refusal}</p>;
  if (mine.review && !changing) {
    return (
      <p style={muted}>
        You gave this template {mine.review.rating} of 5 stars.{" "}
        <button type="button" className="btn-ghost" onClick={() => setChanging(true)}>Change my review</button>
      </p>
    );
  }
  return <Form templateId={templateId} review={mine.review ?? undefined} onDone={() => setChanging(false)} />;
}

function Form({ templateId, review, onDone }: { templateId: string; review?: MarketplaceReview; onDone: () => void }) {
  const { api } = useAuth();
  const submit = useSubmitReview(api, templateId);
  const [rating, setRating] = useState(review?.rating ?? 0);
  const [comment, setComment] = useState(review?.comment ?? "");

  return (
    <form className="card" style={{ padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-3)" }}
      onSubmit={(e) => { e.preventDefault(); submit.mutate({ rating, comment: comment.trim() }, { onSuccess: onDone }); }}>
      <strong>{review ? "Change your review" : "Write a review"}</strong>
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
      <div style={{ display: "flex", gap: 8 }}>
        <button className="btn-primary" type="submit" disabled={rating === 0 || submit.isPending}>
          {submit.isPending ? "Sending…" : review ? "Save changes" : "Submit review"}
        </button>
        {review && <button type="button" className="btn-ghost" onClick={onDone}>Cancel</button>}
      </div>
    </form>
  );
}
