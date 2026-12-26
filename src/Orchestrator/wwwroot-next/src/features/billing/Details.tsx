import { useState } from "react";
import type { CSSProperties, ReactNode } from "react";

// A closed list of facts with a copy button: the place for everything a page
// doesn't have to say up front.

export interface DetailRow { label: string; value: string | number; href?: string }

const row: CSSProperties = { display: "flex", justifyContent: "space-between", gap: "var(--space-3)" };
const label: CSSProperties = { color: "var(--text-tertiary)", whiteSpace: "nowrap" };
const isAddress = (value: string | number) => /0x[0-9a-fA-F]{40}/.test(String(value));

export function Details({ summary, rows, note, action, children }: {
  summary: string; rows: DetailRow[];
  /** Shown beside the copy button, for what `action` has to say. */
  note?: string; action?: ReactNode; children?: ReactNode;
}) {
  const [copied, setCopied] = useState("");

  async function copy() {
    try {
      await navigator.clipboard.writeText(rows.map((r) => `${r.label}\t${r.value}`).join("\r\n"));
      setCopied("Copied");
    } catch { setCopied("Your browser did not allow copying."); }
    setTimeout(() => setCopied(""), 2000);
  }

  return (
    <details style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>
      <summary style={{ width: "fit-content", cursor: "pointer" }}>{summary}</summary>
      <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: "var(--space-3)" }}>
        {children}
        {rows.map((r) => (
          <div key={r.label} style={row}>
            <span style={label}>{r.label}</span>
            <span className={isAddress(r.value) ? "mono" : undefined} style={{ overflowWrap: "anywhere", textAlign: "right" }}>
              {r.href ? <a href={r.href} target="_blank" rel="noreferrer" style={{ color: "var(--text-accent)" }}>{r.value}</a> : r.value}
            </span>
          </div>
        ))}
        <div style={{ display: "flex", alignItems: "center", gap: "var(--space-2)", marginTop: 4 }}>
          {action}
          <span role="status" style={{ ...label, flex: 1, whiteSpace: "normal", textAlign: "right" }}>{copied || note}</span>
          <button type="button" title="Copy" aria-label={`Copy the ${summary.toLowerCase()}`} onClick={copy}
            style={{ display: "inline-flex", padding: 6, border: 0, background: "transparent", color: "inherit", cursor: "pointer" }}>
            <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinejoin="round" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4V5a1 1 0 0 1 1-1h10v1" /></svg>
          </button>
        </div>
      </div>
    </details>
  );
}
