import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { shouldRevealPassword } from "../deploy/deploySubmit";
import { PasswordReveal } from "../deploy/PasswordReveal";
import { vmStatusBadge, type VmStatus } from "../vms/vmStatus";
import { SolutionPlan } from "./SolutionPlan";
import {
  describeLineState, describePort, describeRule, hasWork, useApplySolution, useDeleteSolution, useSaveSolution, useSolution, useSolutionCheck, withoutPart,
  type PartResult, type SolutionDesign, type SolutionView,
} from "./solutions";
import "./solutions.css";

/** /solutions/:id: its VMs, the rules between them, what is wrong, and doing what is left to do. */
export function SolutionPage() {
  const { id = "" } = useParams();
  const { api } = useAuth();
  const { data, isLoading, error } = useSolution(api, id);
  if (isLoading) return <p className="solution-note">Loading…</p>;
  if (error && !data) return <p role="alert" className="solution-error">{error.message}</p>;
  return data ? <Details view={data} /> : null;
}

function Details({ view: { solution, health } }: { view: SolutionView }) {
  const { api } = useAuth();
  const navigate = useNavigate();
  const save = useSaveSolution(api, solution.id);
  const del = useDeleteSolution(api);
  const [name, setName] = useState<string>();                 // undefined = not renaming
  const [results, setResults] = useState<PartResult[]>([]);   // passwords are here only, and gone with the page

  const change = (design: SolutionDesign) => save.mutateAsync({ ...design, revision: solution.revision });
  const pendingLines = health.lines.some((l) => l.state === "planned" || l.state === "leaving");
  const open = solution.parts.some((p) => p.new || p.change) || health.brokenRules.length > 0 || pendingLines;
  const shown = results.find((r) => r.vmId && shouldRevealPassword(r.password ?? undefined));
  const failed = results.filter((r) => r.problem);

  function onRename() {
    if (!name?.trim() || name.trim() === solution.name) return setName(undefined);
    change({ ...solution, name: name.trim() }).then(() => setName(undefined), () => {});
  }
  function onDelete() {
    if (!window.confirm(`Delete the solution "${solution.name}"? Its VMs keep running. Only the rules and private connections between them are gone.`)) return;
    del.mutate(solution.id, { onSuccess: () => navigate("/solutions") });
  }

  return (
    <section className="solution-page">
      <Link to="/solutions">← Solutions</Link>
      <header className="solution-head">
        {name === undefined ? <h1>{solution.name}</h1> : (
          <label className="field"><span>Name</span><input value={name} maxLength={60} autoFocus onChange={(e) => setName(e.target.value)} /></label>
        )}
        <div className="solution-actions">
          {name === undefined
            ? <button className="btn-ghost" onClick={() => setName(solution.name)}>Rename</button>
            : <button className="btn-primary" onClick={onRename} disabled={save.isPending}>Save name</button>}
          <button className="btn-ghost" onClick={onDelete} disabled={del.isPending} style={{ color: "var(--danger)", borderColor: "var(--danger)" }}>Delete</button>
        </div>
      </header>

      {(save.error ?? del.error) && <p role="alert" className="solution-error">{(save.error ?? del.error)!.message}</p>}
      {failed.map((r) => <p key={r.name} role="alert" className="solution-error">{r.name}: {r.problem}</p>)}

      <div className="solution-card">
        <h2>VMs</h2>
        <ul className="solution-rows">
          {health.parts.map((p) => (
            <li key={p.name}>
              <div>
                {p.vmId ? <Link to={`/vms/${p.vmId}`}>{p.vmName ?? p.name}</Link> : p.name}
                <div className="solution-note">
                  {p.status == null ? "still to be created" : vmStatusBadge(p.status as VmStatus | number).label}{p.nodeName && ` on ${p.nodeName}`}
                </div>
                {p.problem && <div className="solution-bad">{p.problem}</div>}
                {p.newerVersion && <div className="solution-note">Version {p.newerVersion} of its template is out. You can upgrade it on its page.</div>}
              </div>
              <button className="btn-ghost" disabled={save.isPending} onClick={() => change(withoutPart(solution, p.name)).catch(() => {})}>
                Take out
              </button>
            </li>
          ))}
        </ul>
        <p>Taking a VM out doesn't stop or delete it.</p>
      </div>

      <div className="solution-card">
        <h2>Rules between them</h2>
        {solution.rules.length === 0 && <p>None.</p>}
        <ul className="solution-rows">
          {solution.rules.map((rule, i) => {
            const text = describeRule(rule);
            return (
              <li key={i}>
                <div>{text}{health.brokenRules.includes(text) && <div className="solution-bad">This doesn't hold now.</div>}</div>
                <button className="btn-ghost" disabled={save.isPending}
                  onClick={() => change({ ...solution, rules: solution.rules.filter((_, j) => j !== i) }).catch(() => {})}>
                  Remove
                </button>
              </li>
            );
          })}
        </ul>
      </div>

      <div className="solution-card">
        <h2>Private connections</h2>
        {health.lines.length === 0 && <p>None. To make one, open a VM's page and choose "Connect to another VM".</p>}
        <ul className="solution-rows">
          {health.lines.map((line) => (
            <li key={`${line.from} ${line.to} ${line.port} ${line.protocol} ${line.state}`}>
              <div>
                {line.from} may reach {line.to}, {describePort(line)}
                <div className={line.problem ? "solution-bad" : "solution-note"}>{describeLineState(line)}</div>
              </div>
              {line.state !== "leaving" && (
                <button className="btn-ghost" disabled={save.isPending}
                  onClick={() => change({
                    ...solution,
                    lines: solution.lines.filter((l) => l.from !== line.from || l.to !== line.to || l.port !== line.port || l.protocol !== line.protocol),
                  }).catch(() => {})}>
                  Remove
                </button>
              )}
            </li>
          ))}
        </ul>
      </div>

      {open && <ToDo view={{ solution, health }} pendingLines={pendingLines} onDone={setResults} />}

      {shown && (
        <PasswordReveal key={shown.vmId} vmId={shown.vmId!} vmName={shown.name} password={shown.password!}
          onDone={() => setResults(results.map((r) => (r === shown ? { ...r, password: null } : r)))} />
      )}
    </section>
  );
}

/** What would put it in order, and the button that does it. */
function ToDo({ view: { solution }, pendingLines, onDone }: { view: SolutionView; pendingLines: boolean; onDone: (results: PartResult[]) => void }) {
  const { api } = useAuth();
  const check = useSolutionCheck(api, solution);
  const apply = useApplySolution(api);
  const plan = check.data;
  const work = pendingLines || (!!plan && hasWork(plan));
  return (
    <div className="solution-card">
      <h2>What is left to do</h2>
      {check.isLoading && <p>Looking for places…</p>}
      {check.error && <p role="alert" className="solution-error">{check.error.message}</p>}
      {plan && <SolutionPlan check={plan} constraintsOf={(name) => solution.parts.find((p) => p.name === name)?.new?.spec.constraints} />}
      {pendingLines && <p>Private connections are set up, or removed, inside the VMs. They keep running.</p>}
      {plan?.fits && !work && <p>Nothing to start. It is on its way or done already.</p>}
      {apply.error && <p role="alert" className="solution-error">{apply.error.message}</p>}
      {plan && (work || !plan.fits) && (
        <button className="btn-primary" style={{ marginTop: 12 }} disabled={!plan.fits || !!plan.creditRefusal || check.isPlaceholderData || apply.isPending}
          onClick={() => apply.mutate({ solution, check: plan }, { onSuccess: onDone })}>
          {apply.isPending ? "Starting…" : "Do this"}
        </button>
      )}
    </div>
  );
}
