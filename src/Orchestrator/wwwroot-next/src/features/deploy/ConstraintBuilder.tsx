import type { ReactNode } from "react";
import type { Api } from "../../api/client";
import type { NodeAdvertisement } from "../nodes/useNodes";
import type { Constraint, ConstraintVocabulary, SchedulingPreview } from "./deploySubmit";
import { CONSTRAINT_PRESETS, isComplete, sameConstraint, togglePreset } from "./constraintPresets";
import {
  addAnother, describeConstraint, describeRejection, freshConstraint, operatorChoices, operatorName, targetGroups, targetName, valueChoices,
} from "./constraintNames";
import { valueIsList, scalarKindForType, useSchedulingPreview, type GpuNeed } from "./useDeploy";

// Scheduling-constraint builder, used wherever rules for a VM's node are chosen (Deploy,
// Migrate). Which targets and comparisons exist comes from the server's vocabulary;
// constraintNames.ts gives them names and values to choose from. The one-click choices
// only add ordinary constraints to the same list. Two tiers: template-imposed constraints
// are shown read-only (they travel in RecommendedSpec and a user can't relax them); the
// user adds their own below.

interface Props {
  vocab?: ConstraintVocabulary;
  nodes?: NodeAdvertisement[];          // online nodes: which countries, GPU models… there are
  locked: Constraint[];                 // template-imposed, read-only
  value: Constraint[];                  // user-added, editable
  onChange: (next: Constraint[]) => void;
  children?: ReactNode;                 // the node count, shown under the rows
}

/** "2 of 3 online nodes match", for the constraints as they stand now. */
export function MatchingNodes({ api, constraints, qualityTier, gpu }: { api: Api; constraints: Constraint[]; qualityTier: number; gpu?: GpuNeed }) {
  const complete = constraints.filter(isComplete);
  const { data, error, isPlaceholderData } = useSchedulingPreview(api, complete, qualityTier, undefined, true, gpu);
  return (
    <MatchCount data={data} error={error} stale={isPlaceholderData} constraints={complete}>
      {gpu ? "these constraints, the performance tier and the graphics card you chose. Other free" : "these constraints and the performance tier you chose. Free"} space is checked when you deploy.
    </MatchCount>
  );
}

export function MatchCount({ data, error, stale, constraints, children }: {
  data?: SchedulingPreview; error: Error | null; stale: boolean; constraints: Constraint[]; children: ReactNode;
}) {
  const small = { fontSize: "var(--text-sm)", lineHeight: 1.4 } as const;
  if (error) return <span role="status" style={{ ...small, color: "var(--text-secondary)" }}>Couldn't count matching nodes: {error.message}</span>;
  if (!data) return <span role="status" style={{ ...small, color: "var(--text-secondary)" }}>Counting matching nodes…</span>;
  const none = data.eligible === 0;
  return (
    <div role="status" style={{ ...small, opacity: stale ? 0.6 : 1 }}>
      <span style={{ color: none ? "var(--warning)" : "var(--text-primary)", fontWeight: "var(--fw-medium)" }}>
        {data.eligible} of {data.totalOnline} online nodes match
      </span>
      <span style={{ color: "var(--text-secondary)" }}>
        {" "}{children}
      </span>
      {none && !stale && data.rejectionReasons.length > 0 && (
        <ul style={{ margin: "var(--space-1) 0 0", paddingLeft: "1.2em", color: "var(--text-secondary)", fontSize: "var(--text-xs)" }}>
          {data.rejectionReasons.map((r) => (
            <li key={r.reason}>{r.count} {r.count === 1 ? "node" : "nodes"} left out by: {describeRejection(r.reason, constraints)}</li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** Render a stored value as text (locked display + text inputs). */
export function valueToText(value: unknown): string {
  if (Array.isArray(value)) return value.join(", ");
  if (value === true) return "true";
  if (value === false) return "false";
  return value == null ? "" : String(value);
}

/** Parse a text input back into the typed value the API expects. */
export function textToValue(
  text: string,
  isList: boolean,
  kind: "number" | "boolean" | "text",
): unknown {
  if (isList) return text.split(",").map((s) => s.trim()).filter(Boolean);
  if (kind === "number") { const n = Number(text); return text === "" || !Number.isFinite(n) ? text : n; }
  if (kind === "boolean") return text === "true";
  return text;
}

const EMPTY: Constraint = { target: "", operator: "", value: "" };

/** What the constraint asks for: picked from a list, or typed where there is none to pick from. */
function ConstraintValue({ constraint, type, nodes, onChange }: {
  constraint: Constraint; type?: string; nodes: NodeAdvertisement[]; onChange: (value: unknown) => void;
}) {
  const { target, operator, value } = constraint;
  const choices = valueChoices(target, nodes, value);
  const isList = valueIsList(operator);
  const kind = scalarKindForType(type);

  if (!choices) {
    return (
      <input
        aria-label="Value"
        type={!isList && kind === "number" ? "number" : "text"}
        placeholder={isList ? "comma, separated" : "value"}
        value={valueToText(value)}
        onChange={(e) => onChange(textToValue(e.target.value, isList, kind))}
      />
    );
  }

  if (!isList) {
    return (
      <select aria-label="Value" value={String(value)} onChange={(e) => onChange(choices.find((o) => String(o.value) === e.target.value)?.value ?? "")}>
        {choices.length === 0 && <option value="">None online now</option>}
        {choices.map((o) => <option key={String(o.value)} value={String(o.value)}>{o.label}</option>)}
      </select>
    );
  }

  const chosen = Array.isArray(value) ? (value as unknown[]) : [];
  const rest = choices.filter((o) => !chosen.includes(o.value));
  return (
    <>
      {choices.filter((o) => chosen.includes(o.value)).map((o) => (
        <button
          key={String(o.value)}
          type="button"
          className="btn-ghost toggle"
          aria-pressed="true"
          aria-label={`Remove ${o.label}`}
          onClick={() => onChange(chosen.filter((v) => v !== o.value))}
        >
          {o.label} ✕
        </button>
      ))}
      {(rest.length > 0 || chosen.length === 0) && (
        <select
          aria-label="Value"
          value=""
          disabled={rest.length === 0}
          onChange={(e) => onChange([...chosen, choices.find((o) => String(o.value) === e.target.value)!.value])}
        >
          <option value="">{rest.length > 0 ? addAnother(target) : "None online now"}</option>
          {rest.map((o) => <option key={String(o.value)} value={String(o.value)}>{o.label}</option>)}
        </select>
      )}
    </>
  );
}

export function ConstraintBuilder({ vocab, nodes = [], locked, value, onChange, children }: Props) {
  const groups = targetGroups(vocab);

  const presets = CONSTRAINT_PRESETS.filter((p) => vocab?.targets.includes(p.constraint.target));
  const isLocked = (c: Constraint) => locked.some((l) => sameConstraint(l, c));
  const isOn = (c: Constraint) => isLocked(c) || value.some((v) => sameConstraint(v, c));

  const updateRow = (i: number, patch: Partial<Constraint>) =>
    onChange(value.map((c, idx) => (idx === i ? { ...c, ...patch } : c)));
  const removeRow = (i: number) => onChange(value.filter((_, idx) => idx !== i));
  const addRow = () => onChange([...value, EMPTY]);

  return (
    <div className="field">
      <span>Scheduling constraints</span>

      {presets.length > 0 && (
        <div role="group" aria-label="Common choices" style={{ display: "flex", flexWrap: "wrap", gap: 8 }}>
          {presets.map((p) => (
            <button
              key={p.label}
              type="button"
              className="btn-ghost toggle"
              title={p.hint}
              aria-pressed={isOn(p.constraint)}
              disabled={isLocked(p.constraint)}
              onClick={() => onChange(togglePreset(value, p.constraint))}
            >
              {p.label}
            </button>
          ))}
        </div>
      )}
      {presets.filter((p) => isOn(p.constraint)).map((p) => (
        <span key={p.label} style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", lineHeight: 1.4 }}>
          {p.label}: {p.hint}
        </span>
      ))}

      {locked.length > 0 && (
        <div style={{ display: "grid", gap: "var(--space-1)", marginBottom: "var(--space-1)" }}>
          {locked.map((c, i) => (
            <div key={`locked-${i}`} style={{ display: "flex", flexWrap: "wrap", gap: "0 8px", alignItems: "baseline", opacity: 0.8 }}>
              <span style={{ fontSize: "var(--text-sm)", overflowWrap: "anywhere" }}>{describeConstraint(c)}</span>
              <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)" }}>· set by template</span>
            </div>
          ))}
        </div>
      )}

      {value.map((c, i) => (
        <div key={i} style={{ display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap" }}>
          <select
            aria-label="Constraint"
            value={c.target}
            onChange={(e) => updateRow(i, e.target.value ? freshConstraint(vocab, nodes, e.target.value) : EMPTY)}
          >
            <option value="">Choose…</option>
            {c.target && !groups.some(([, ts]) => ts.includes(c.target)) && <option value={c.target}>{targetName(c.target)}</option>}
            {groups.map(([group, targets]) => (
              <optgroup key={group} label={group}>
                {targets.map((t) => <option key={t} value={t}>{targetName(t)}</option>)}
              </optgroup>
            ))}
          </select>

          {c.target && (
            <select
              aria-label="Comparison"
              value={c.operator}
              onChange={(e) => updateRow(i, valueIsList(e.target.value) === valueIsList(c.operator)
                ? { operator: e.target.value }
                : freshConstraint(vocab, nodes, c.target, e.target.value))}
            >
              {operatorChoices(vocab, c.target, c.operator).map((op) => <option key={op} value={op}>{operatorName(op)}</option>)}
            </select>
          )}

          {c.operator && (
            <ConstraintValue constraint={c} type={vocab?.targetTypes[c.target]} nodes={nodes} onChange={(v) => updateRow(i, { value: v })} />
          )}

          <button
            type="button"
            className="btn-ghost"
            onClick={() => removeRow(i)}
            aria-label="Remove constraint"
            style={{ fontSize: "var(--text-sm)" }}
          >
            ✕
          </button>
        </div>
      ))}

      <button
        type="button"
        className="btn-ghost"
        onClick={addRow}
        style={{ alignSelf: "start", fontSize: "var(--text-sm)" }}
      >
        + Add constraint
      </button>

      {children}

      <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-xs)", lineHeight: 1.4 }}>
        Only nodes matching every constraint can host this VM. Fewer, broader constraints schedule faster.
      </span>
    </div>
  );
}
