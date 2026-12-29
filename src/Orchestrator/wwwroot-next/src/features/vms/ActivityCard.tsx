import { useState, type CSSProperties } from "react";
import { Link } from "react-router-dom";
import { activityBy, activityTone, inLocalTime, shortTime, type VmLogEntry } from "./vmActivity";

const COLOR = { info: "var(--text-primary)", warning: "var(--warning)", error: "var(--danger)" };
const FIRST = 3;
const MORE = 10;

type Line = VmLogEntry & { vmId?: string; vmName?: string };

/**
 * What happened to a VM (or, with vmName, to several), newest first: the last few
 * entries, and each "Show more" adds older ones below them.
 */
export function ActivityCard({ title, entries, isOwner = true, style }: { title: string; entries: Line[]; isOwner?: boolean; style?: CSSProperties }) {
  const [shown, setShown] = useState(FIRST);
  return (
    <section className="card" style={{ padding: "12px 18px", ...style }}>
      <h2 className="card-title" style={{ marginBottom: 6 }}>{title}</h2>
      <ul style={{ listStyle: "none" }}>
        {entries.slice(0, shown).map((e, i) => (
          <li key={`${e.timestamp}-${i}`} style={{ display: "flex", flexWrap: "wrap", alignItems: "baseline", columnGap: 12, padding: "3px 0", fontSize: "var(--text-sm)" }}>
            <span style={{ color: COLOR[activityTone(e.level)], flex: "1 1 200px", minWidth: 0, overflowWrap: "anywhere" }}>
              {e.vmId && <><Link to={`/vms/${e.vmId}`} style={{ color: "var(--text-accent)" }}>{e.vmName}</Link>{" · "}</>}
              {inLocalTime(e.text)}
            </span>
            <span title={new Date(e.timestamp).toLocaleString()} style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
              {activityBy(e.source, isOwner)} · {shortTime(e.timestamp)}
            </span>
          </li>
        ))}
      </ul>
      {entries.length > FIRST && (
        <div style={{ display: "flex", gap: 8, marginTop: 6 }}>
          {entries.length > shown && <button className="btn-ghost" style={SMALL} onClick={() => setShown(shown + MORE)}>Show more</button>}
          {shown > FIRST && <button className="btn-ghost" style={SMALL} onClick={() => setShown(FIRST)}>Show less</button>}
        </div>
      )}
    </section>
  );
}

const SMALL = { padding: "2px 10px", fontSize: "var(--text-xs)" };
