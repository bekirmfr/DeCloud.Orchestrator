import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { useSolutions } from "./solutions";
import "./solutions.css";

/** /solutions: VMs that belong together. */
export function SolutionsPage() {
  const { api } = useAuth();
  const { data, isLoading, error } = useSolutions(api);
  return (
    <section className="solution-page">
      <Link to="/vms">← VMs</Link>
      <h1>Solutions</h1>
      <p className="solution-note">
        VMs that belong together, with the rules and private connections between them. To make one, deploy a VM and choose "On the same node as" one
        that runs already, or open a VM's page and choose "Connect to another VM".
      </p>
      {isLoading && <p className="solution-note">Loading…</p>}
      {error && <p role="alert" className="solution-error">{error.message}</p>}
      {data?.length === 0 && <p className="solution-note">No solutions yet.</p>}
      {!!data?.length && (
        <ul className="solution-rows">
          {data.map(({ solution, health }) => (
            <li key={solution.id}>
              <div>
                <Link to={`/solutions/${solution.id}`}>{solution.name}</Link>
                <div className="solution-note">{solution.parts.map((p) => p.name).join(", ") || "no VMs"}</div>
              </div>
              <span className={health.healthy ? "solution-ok" : "solution-bad"}>{health.healthy ? "All good" : "Needs a look"}</span>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
