import type { CSSProperties, ReactNode } from "react";

// How a VM's size and place are written, in one spot so every page says it the same way.

/** "1 core", "4 cores". */
export const cores = (n: number) => `${n} ${n === 1 ? "core" : "cores"}`;

/** Decoration beside text that already says it, so screen readers skip it. */
function Icon({ children }: { children: ReactNode }) {
  return (
    <svg
      aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75}
      strokeLinecap="round" strokeLinejoin="round"
      style={{ width: "1.2em", height: "1.2em", flexShrink: 0, opacity: 0.8 }}
    >
      {children}
    </svg>
  );
}

const item: CSSProperties = { display: "inline-flex", alignItems: "center", gap: "0.4em", whiteSpace: "nowrap" };

/** Cores, memory and (when given) disk, each with its icon. Wraps between items, never inside one. */
export function VmSpec({ cpu, memoryGb, diskGb }: { cpu: number; memoryGb: string | number; diskGb?: string | number }) {
  return (
    <span style={{ display: "inline-flex", flexWrap: "wrap", gap: "2px 1em" }}>
      <span style={item}>
        <Icon><rect x="6" y="6" width="12" height="12" rx="2" /><path d="M10 2v4M14 2v4M10 18v4M14 18v4M2 10h4M2 14h4M18 10h4M18 14h4" /></Icon>
        {cores(cpu)}
      </span>
      <span style={item}>
        <Icon><path d="M2 7h20v10h-9l-1-2-1 2H2zM7 10v3M12 10v2M17 10v3" /></Icon>
        {memoryGb} GB RAM
      </span>
      {diskGb != null && (
        <span style={item}>
          <Icon><ellipse cx="12" cy="5" rx="8" ry="3" /><path d="M4 5v14c0 1.7 3.6 3 8 3s8-1.3 8-3V5M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3" /></Icon>
          {diskGb} GB disk
        </span>
      )}
    </span>
  );
}

/** Where something runs, with a globe in front. */
export function Place({ children }: { children: ReactNode }) {
  return (
    <span style={{ display: "inline-flex", alignItems: "center", gap: "0.4em", minWidth: 0 }}>
      <Icon><circle cx="12" cy="12" r="10" /><path d="M2 12h20M12 2c5 5.5 5 14.5 0 20c-5-5.5-5-14.5 0-20" /></Icon>
      <span>{children}</span>
    </span>
  );
}
