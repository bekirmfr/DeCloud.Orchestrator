import { useState, type CSSProperties } from "react";
import { Link } from "react-router-dom";
import { activityBy, activityTone, shortTime, type VmLogEntry } from "./vmActivity";

const COLOR = { info: "var(--text-primary)", warning: "var(--warning)", error: "var(--danger)" };
const LAST = 3;
const PAGE = 10;

type Line = VmLogEntry & { vmId?: string; vmName?: string };

/**
 * What happened to a VM (or, with vmName, to several), newest first. Small: the last
 * few entries, one line each. Opened: every entry, in full, with who did it.
 * In a grid it takes the whole width while it is open.
 */
export function ActivityCard({ title, entries, isOwner = true, style }: { title: string; entries: Line[]; isOwner?: boolean; style?: CSSProperties }) {
  const [open, setOpen] = useState(false);
  const [all, setAll] = useState(false);
  const lines = entries.slice(0, !open ? LAST : all ? entries.length : PAGE);
  return (
    <section className="card" style={{ padding: "12px 18px", minWidth: 0, ...style, ...(open && { gridColumn: "1 / -1" }) }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 12, marginBottom: 6 }}>
        <h2 className="card-title">{title}</h2>
        <button className="btn-ghost" aria-expanded={open} onClick={() => { setOpen(!open); setAll(false); }} style={{ padding: "2px 10px", fontSize: "var(--text-xs)" }}>
          {open ? "Show less" : "Show more"}
        </button>
      </div>
      <ul style={{ listStyle: "none" }}>
        {lines.map((e, i) => {
          const text = (
            <>
              {e.vmId && <><Link to={`/vms/${e.vmId}`} style={{ color: "var(--text-accent)" }}>{e.vmName}</Link>{" · "}</>}
              {e.text}
            </>
          );
          const color = COLOR[activityTone(e.level)];
          return open ? (
            <li key={`${e.timestamp}-${i}`} style={{ borderTop: "1px solid var(--border-subtle)", padding: "8px 0", fontSize: "var(--text-sm)" }}>
              <div style={{ color, overflowWrap: "anywhere" }}>{text}</div>
              <div style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)", marginTop: 2 }}>
                {new Date(e.timestamp).toLocaleString()} · {activityBy(e.source, isOwner)}
              </div>
            </li>
          ) : (
            <li key={`${e.timestamp}-${i}`} title={e.text} style={{ display: "flex", gap: 12, padding: "3px 0", fontSize: "var(--text-sm)" }}>
              <span style={{ color, flex: 1, minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{text}</span>
              <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)", flex: "none", alignSelf: "center" }}>{shortTime(e.timestamp)}</span>
            </li>
          );
        })}
      </ul>
      {open && entries.length > PAGE && (
        <button className="btn-ghost" onClick={() => setAll(!all)} style={{ marginTop: 8 }}>
          {all ? `Show newest ${PAGE}` : `Show all ${entries.length}`}
        </button>
      )}
    </section>
  );
}
