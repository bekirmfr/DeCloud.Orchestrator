import { useState } from "react";
import { Link } from "react-router-dom";
import { activityBy, activityTone, type VmLogEntry } from "./vmActivity";

const COLOR = { info: "var(--text-primary)", warning: "var(--warning)", error: "var(--danger)" };

type Line = VmLogEntry & { vmId?: string; vmName?: string };

/** What happened to a VM (or, with vmName, to several), newest first. */
export function ActivityList({ entries, isOwner = true, shown = 10 }: { entries: Line[]; isOwner?: boolean; shown?: number }) {
  const [all, setAll] = useState(false);
  const lines = all ? entries : entries.slice(0, shown);
  return (
    <>
      <ul style={{ listStyle: "none" }}>
        {lines.map((e, i) => (
          <li key={`${e.timestamp}-${i}`} style={{ borderTop: i === 0 && e.vmId ? undefined : "1px solid var(--border-subtle)", padding: "8px 0", fontSize: "var(--text-sm)" }}>
            <div style={{ color: COLOR[activityTone(e.level)], overflowWrap: "anywhere" }}>
              {e.vmId && <><Link to={`/vms/${e.vmId}`} style={{ color: "var(--text-accent)" }}>{e.vmName}</Link>{" · "}</>}
              {e.text}
            </div>
            <div style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)", marginTop: 2 }}>
              {new Date(e.timestamp).toLocaleString()} · {activityBy(e.source, isOwner)}
            </div>
          </li>
        ))}
      </ul>
      {entries.length > shown && (
        <button className="btn-ghost" onClick={() => setAll(!all)} style={{ marginTop: 8 }}>
          {all ? "Show fewer" : `Show all ${entries.length}`}
        </button>
      )}
    </>
  );
}
