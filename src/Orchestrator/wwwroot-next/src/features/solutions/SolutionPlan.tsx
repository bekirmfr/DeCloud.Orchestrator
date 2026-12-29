import { credits } from "../billing/useBalance";
import type { Constraint } from "../deploy/deploySubmit";
import { describeAction, describeProblem, type SolutionCheck } from "./solutions";
import "./solutions.css";

/** What the dry run says about each VM, and what all of it costs. */
export function SolutionPlan({ check, constraintsOf }: {
  check: SolutionCheck;
  constraintsOf?: (part: string) => Constraint[] | undefined;
}) {
  return (
    <div className="solution-plan" role="status">
      <ul>
        {check.parts.map((p) => (
          <li key={p.name}>
            <strong>{p.name}</strong>{" "}
            {p.problems.length === 0
              ? <>{describeAction(p)}.{p.hourlyRate != null && ` ${credits(p.hourlyRate.toFixed(4))}/h.`}{p.templateFee > 0 && ` One-time fee: ${credits(p.templateFee)}.`}</>
              : <span className="solution-bad">has no place now:</span>}
            {p.problems.length > 0 && (
              <ul>{p.problems.map((q) => (
                <li key={q.reason}>{describeProblem(q.reason, constraintsOf?.(p.name))}{q.count > 1 && ` (${q.count} nodes)`}</li>
              ))}</ul>
            )}
          </li>
        ))}
      </ul>
      {check.fits && check.hourlyRate != null && (
        <p>All together: {credits(check.hourlyRate.toFixed(4))}/h{!!check.templateFees && `, and ${credits(check.templateFees)} once`}.</p>
      )}
      {!check.fits && check.gaveUp && <p>There were too many ways to try them all, so there may still be one that fits.</p>}
      {!check.fits && check.termsToAccept.length > 0 && <p>Some nodes would fit if you accepted their extra terms.</p>}
      {check.creditRefusal && <p className="solution-bad">{check.creditRefusal}</p>}
    </div>
  );
}
