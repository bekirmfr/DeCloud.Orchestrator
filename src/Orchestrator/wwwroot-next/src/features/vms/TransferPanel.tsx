import { isOpen, type Transfer } from "./transferQueue";
import { formatSize } from "./fileFormat";

// A folder can hold thousands of files; the page would crawl if it drew them all.
const SHOWN = 100;
const ORDER = { active: 0, error: 1, waiting: 2, cancelled: 3, done: 4 };

export function formatTimeLeft(seconds: number): string {
  if (seconds < 60) return `${Math.max(1, Math.round(seconds))} s left`;
  if (seconds < 3600) return `${Math.round(seconds / 60)} min left`;
  return `${(seconds / 3600).toFixed(1)} h left`;
}

function describe(t: Transfer): string {
  switch (t.state) {
    case "waiting": return "Waiting";
    case "done": return "Done";
    case "cancelled": return "Cancelled";
    case "error": return `Failed: ${t.error}`;
    default: {
      const percent = `${percentOf(t)}%`;
      if (t.speed <= 0) return percent;
      return `${percent} · ${formatSize(Math.round(t.speed))}/s · ${formatTimeLeft((t.size - t.done) / t.speed)}`;
    }
  }
}
const percentOf = (t: Transfer) => (t.state === "done" ? 100 : t.size > 0 ? Math.min(100, Math.round((t.done / t.size) * 100)) : 0);

export function TransferPanel({ transfers, mobile, onCancel, onCancelAll, onClear }: {
  transfers: Transfer[]; mobile: boolean; onCancel: (id: number) => void; onCancelAll: () => void; onClear: () => void;
}) {
  const open = transfers.filter(isOpen).length;
  const shown = [...transfers].sort((a, b) => ORDER[a.state] - ORDER[b.state] || a.id - b.id).slice(0, SHOWN);
  const small = { fontSize: "var(--text-xs)", padding: "2px 8px", minHeight: mobile ? 36 : undefined };

  return (
    <aside style={{ ...(mobile ? { maxHeight: "40%" } : { width: 300 }), flex: "none", border: "1px solid var(--border)", borderRadius: "var(--radius-sm)", display: "flex", flexDirection: "column", overflow: "hidden" }}>
      <div style={{ display: "flex", gap: 6, alignItems: "center", padding: "6px 10px", background: "var(--surface-1)", fontSize: "var(--text-sm)", fontWeight: "var(--fw-medium)" }}>
        <span style={{ flex: 1 }}>Transfers{transfers.length > 0 && ` ${transfers.length - open}/${transfers.length}`}</span>
        {open > 0 && <button className="btn-ghost" style={small} onClick={onCancelAll}>Cancel all</button>}
        {open < transfers.length && <button className="btn-ghost" style={small} onClick={onClear}>Clear</button>}
      </div>
      <div style={{ overflow: "auto", flex: 1, padding: "var(--space-2)", display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
        {transfers.length === 0 && <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>No transfers.</span>}
        {shown.map((t) => (
          <div key={t.id} style={{ display: "flex", flexDirection: "column", gap: 3, flex: "none" }}>
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", fontSize: "var(--text-xs)", gap: 6 }}>
              <span title={t.path} style={{ flex: 1, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{t.type === "upload" ? "⬆" : "⬇"} {t.name}</span>
              <span style={{ color: "var(--text-secondary)", fontFamily: "var(--font-mono)" }}>{formatSize(t.size)}</span>
              {isOpen(t) && <button className="btn-ghost" style={small} aria-label={`Cancel ${t.name}`} onClick={() => onCancel(t.id)}>Cancel</button>}
            </div>
            <div style={{ height: 4, background: "var(--surface-2)", borderRadius: 2, overflow: "hidden" }}>
              <div style={{ width: `${percentOf(t)}%`, height: "100%", background: t.state === "error" ? "var(--danger)" : t.state === "cancelled" ? "var(--text-tertiary)" : "var(--accent)" }} />
            </div>
            <span style={{ fontSize: "var(--text-xs)", color: "var(--text-secondary)" }}>{describe(t)}</span>
          </div>
        ))}
        {transfers.length > shown.length && <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)" }}>and {transfers.length - shown.length} more</span>}
      </div>
    </aside>
  );
}
