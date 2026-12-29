import { mbps } from "../nodes/networkSpeed";
import { useState, type ReactNode } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { credits } from "../billing/useBalance";
import { ConstraintBuilder, MatchCount } from "../deploy/ConstraintBuilder";
import { isComplete } from "../deploy/constraintPresets";
import { countryName } from "../deploy/constraintNames";
import { AddressListCredit, CountryCheck } from "../nodes/Place";
import type { Constraint } from "../deploy/deploySubmit";
import { useConstraintVocabulary } from "../deploy/useDeploy";
import { useOnlineNodes } from "../nodes/useNodes";
import { canMigrate, useMigrationOptions, useStartMigration, type MigrationNode } from "./migration";
import { useVm, type VmDetail } from "./useVms";
import { MoreNodesForVm } from "./VmTerms";
import "./migration.css";

/** /vms/:id/migrate: where the VM may go, to which node, and when. */
export function MigratePage() {
  const { id = "" } = useParams();
  const { api } = useAuth();
  const { data, isLoading, error } = useVm(api, id);

  if (isLoading) return <p style={{ color: "var(--text-secondary)" }}>Loading…</p>;
  if (error) return <p role="alert" style={{ color: "var(--danger)" }}>{error.message}</p>;
  if (!data) return null;
  return (
    <section className="migrate-page">
      <Link to={`/vms/${id}`} className="migrate-back">← {data.vm.name}</Link>
      <h1>Migrate {data.vm.name}</h1>
      {canMigrate(data.vm)
        ? <MigrateForm id={id} vm={data.vm} />
        : <p>{data.vm.move ? "This VM is already being migrated." : "Only a running VM can be migrated. Start it first."}</p>}
    </section>
  );
}

const rate = (perHour: number) => `${credits(perHour.toFixed(4))}/h`;

function MigrateForm({ id, vm }: { id: string; vm: VmDetail }) {
  const { api } = useAuth();
  const navigate = useNavigate();
  const vocab = useConstraintVocabulary(api);
  const onlineNodes = useOnlineNodes(api);
  const [constraints, setConstraints] = useState<Constraint[]>(vm.spec.constraints ?? []);
  const [nodeId, setNodeId] = useState<string>();           // undefined = choose for me
  const [whenISaySo, setWhenISaySo] = useState(false);

  const complete = constraints.filter(isComplete);
  const options = useMigrationOptions(api, id, complete);
  const start = useStartMigration(api, id);

  const nodes = [...(options.data?.nodes ?? [])].sort((a, b) => a.hourlyRate - b.hourlyRate);
  const chosen = nodes.find((n) => n.nodeId === nodeId);

  return (
    <div className="migrate-columns">
      <div className="migrate-steps">
        <section className="migration-card">
          <h2>1. Where it may run</h2>
          <ConstraintBuilder vocab={vocab.data} nodes={onlineNodes} locked={[]} value={constraints} onChange={setConstraints}>
            <MatchCount
              data={options.data && { ...options.data, eligible: options.data.nodes.length }}
              error={options.error}
              stale={options.isPlaceholderData}
              constraints={complete}
            >
              and have room for this VM. The node it is on now is not counted.
            </MatchCount>
          </ConstraintBuilder>
        </section>

        <section className="migration-card">
          <h2>2. Node</h2>
          {nodes.length === 0 ? (
            <p>No node to show. Change the constraints above to see nodes again.</p>
          ) : (
            <div role="radiogroup" aria-label="Node" className="migrate-choices">
              <Choice name="node" checked={!chosen} onChoose={() => setNodeId(undefined)}
                title="Choose for me" detail="The best match at the moment of migrating" />
              {nodes.map((n) => (
                <Choice key={n.nodeId} name="node" checked={chosen?.nodeId === n.nodeId} onChoose={() => setNodeId(n.nodeId)}
                  title={n.name} detail={describeNode(n)} price={rate(n.hourlyRate)} />
              ))}
            </div>
          )}
          <MoreNodesForVm api={api} vmId={id} constraints={complete} />
          {nodes.some((n) => n.countryConfirmed) && <AddressListCredit />}
        </section>

        <section className="migration-card">
          <h2>3. When to switch over</h2>
          <div role="radiogroup" aria-label="When to switch over" className="migrate-choices">
            <Choice name="when" checked={!whenISaySo} onChoose={() => setWhenISaySo(false)}
              title="As soon as everything is ready" detail="The VM is shut down and started on the new node by itself." />
            <Choice name="when" checked={whenISaySo} onChoose={() => setWhenISaySo(true)}
              title="When I say so" detail="This VM's page shows when the copy is ready. The VM keeps running until you press Switch over." />
          </div>
        </section>
      </div>

      <section className="migration-card migrate-summary">
        <h2>What will happen</h2>
        <ol>
          <li>A full copy is made on the new node. Your VM keeps running.</li>
          <li>The VM is shut down normally and the last changes are copied.</li>
          <li>It starts on the new node. Expect it to be off for some minutes.</li>
        </ol>
        <dl>
          <dt>Price now</dt><dd>{options.data ? rate(options.data.currentHourlyRate) : "…"}</dd>
          <dt>Price after</dt><dd>{priceAfter(nodes, chosen)}</dd>
          <dt>Files and passwords</dt><dd>stay</dd>
          <dt>Web address</dt><dd>stays</dd>
          <dt>Custom ports</dt><dd>get new numbers</dd>
        </dl>
        <p>If anything goes wrong, the VM starts again where it was.</p>
        {start.error && <p role="alert" className="migration-error">{start.error.message}</p>}
        <button
          type="button"
          className="btn-primary"
          disabled={nodes.length === 0 || options.isPlaceholderData || start.isPending}
          onClick={() => start.mutate({ constraints: complete, nodeId: chosen?.nodeId, whenISaySo }, { onSuccess: () => navigate(`/vms/${id}`) })}
        >
          {start.isPending ? "Starting…" : "Start migration"}
        </button>
        <Link to={`/vms/${id}`} className="btn-ghost">Cancel</Link>
      </section>
    </div>
  );
}

function describeNode(n: MigrationNode): ReactNode {
  const rest = [
    `uptime ${n.uptimePercentage.toFixed(1)}%`,
    n.networkSpeed && `${mbps(n.networkSpeed.downloadBitsPerSecond)} down, ${mbps(n.networkSpeed.uploadBitsPerSecond)} up`,
  ].filter(Boolean).join(" · ");
  return <>{countryName(n.country) ?? "country not given"}{n.countryConfirmed && <CountryCheck />} · {rest}</>;
}

function priceAfter(nodes: MigrationNode[], chosen?: MigrationNode): string {
  const low = chosen ?? nodes[0];
  const high = chosen ?? nodes[nodes.length - 1];
  if (!low || !high) return "no node matches";
  return low.hourlyRate === high.hourlyRate ? rate(low.hourlyRate) : `${low.hourlyRate.toFixed(4)} to ${rate(high.hourlyRate)}`;
}

function Choice({ name, checked, onChoose, title, detail, price }: {
  name: string; checked: boolean; onChoose: () => void; title: string; detail: ReactNode; price?: string;
}) {
  return (
    <label className="migrate-choice">
      <input type="radio" name={name} checked={checked} onChange={onChoose} />
      <span className="migrate-choice-text"><strong>{title}</strong><span>{detail}</span></span>
      {price && <span className="migrate-price">{price}</span>}
    </label>
  );
}
