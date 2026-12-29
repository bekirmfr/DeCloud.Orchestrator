import { mbps } from "../nodes/networkSpeed";
import { useState, type ChangeEvent, type ReactNode } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { credits } from "../billing/useBalance";
import { ConstraintBuilder, MatchCount } from "../deploy/ConstraintBuilder";
import { isComplete, sameConstraint } from "../deploy/constraintPresets";
import { countryName, describeRejection } from "../deploy/constraintNames";
import { AddressListCredit, CountryCheck } from "../nodes/Place";
import type { Constraint } from "../deploy/deploySubmit";
import { useConstraintVocabulary } from "../deploy/useDeploy";
import { useOnlineNodes } from "../nodes/useNodes";
import { canMigrate, useMigrationOptions, useStartMigration, whatHappens, type MigrationNode } from "./migration";
import { useVm, type VmDetail } from "./useVms";
import { MoreNodesForVm } from "./VmTerms";
import "./migration.css";

/** /vms/:id/migrate: how big the VM is, where it may run, on which node, and when it moves. */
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
      <h1>Size and placement of {data.vm.name}</h1>
      {canMigrate(data.vm)
        ? <MigrateForm id={id} vm={data.vm} />
        : <p>{data.vm.move ? "This VM is already being changed." : "Only a running VM can be changed or migrated. Start it first."}</p>}
    </section>
  );
}

const GB = 1024 ** 3;
const rate = (perHour: number) => `${credits(perHour.toFixed(4))}/h`;

function MigrateForm({ id, vm }: { id: string; vm: VmDetail }) {
  const { api } = useAuth();
  const navigate = useNavigate();
  const vocab = useConstraintVocabulary(api);
  const onlineNodes = useOnlineNodes(api);
  const [constraints, setConstraints] = useState<Constraint[]>(vm.spec.constraints ?? []);
  const [size, setSize] = useState({
    cpu: vm.spec.virtualCpuCores, memoryGb: vm.spec.memoryBytes / GB, diskGb: vm.spec.diskBytes / GB,
  });
  const [nodeId, setNodeId] = useState<string>();           // undefined = stay if possible, "" = choose for me
  const [whenISaySo, setWhenISaySo] = useState(false);

  const complete = constraints.filter(isComplete);
  const wanted = {
    virtualCpuCores: size.cpu, memoryBytes: Math.round(size.memoryGb * GB), diskBytes: Math.round(size.diskGb * GB),
  };
  const isSize = Number.isInteger(size.cpu) && size.cpu > 0 && size.memoryGb > 0 && size.diskGb > 0; // false while a field is empty
  const options = useMigrationOptions(api, id, complete, isSize ? wanted : undefined);
  const start = useStartMigration(api, id);

  // The VM has the rules of its template's author among its own. They are shown, but not to change.
  const fixed = options.data?.fixedRules ?? [];
  const isFixed = (c: Constraint) => fixed.some((f) => sameConstraint(f, c));
  const sent = [...complete, ...fixed.filter((f) => !complete.some((c) => sameConstraint(c, f)))];

  const nodes = [...(options.data?.nodes ?? [])].sort((a, b) => a.hourlyRate - b.hourlyRate);
  const own = options.data?.ownNodeRejection ? undefined : options.data?.ownNode ?? undefined;
  const chosen = nodeId === "" ? undefined : nodes.find((n) => n.nodeId === nodeId) ?? own;
  const stays = !!chosen && chosen === own;
  const newSize = !!options.data?.newSize;
  const changed = !stays || newSize || JSON.stringify(complete) !== JSON.stringify(vm.spec.constraints ?? []);
  const field = (key: keyof typeof size) => ({
    type: "number", value: Number.isNaN(size[key]) ? "" : size[key],
    onChange: (e: ChangeEvent<HTMLInputElement>) => setSize({ ...size, [key]: e.target.valueAsNumber }),
  });

  return (
    <div className="migrate-columns">
      <div className="migrate-steps">
        <section className="migration-card">
          <h2>1. Size</h2>
          <div className="migrate-size">
            <label className="field"><span>CPU cores</span><input min={1} max={32} {...field("cpu")} /></label>
            <label className="field"><span>Memory (GB)</span><input min={0.5} max={128} step="any" {...field("memoryGb")} /></label>
            <label className="field"><span>Disk (GB)</span><input min={vm.spec.diskBytes / GB} max={2000} step="any" {...field("diskGb")} /></label>
          </div>
          <p>A disk can only grow. For a new size, the VM is off for a moment.</p>
        </section>

        <section className="migration-card">
          <h2>2. Where it may run</h2>
          <ConstraintBuilder vocab={vocab.data} nodes={onlineNodes} locked={fixed}
            value={constraints.filter((c) => !isFixed(c))}
            onChange={(own) => setConstraints([...own, ...constraints.filter(isFixed)])}>
            <MatchCount
              data={options.data && { ...options.data, eligible: options.data.nodes.length }}
              error={options.error}
              stale={options.isPlaceholderData}
              constraints={sent}
            >
              and have room for this VM. The node it is on now is shown below, but not counted here.
            </MatchCount>
          </ConstraintBuilder>
        </section>

        <section className="migration-card">
          <h2>3. Node</h2>
          {options.data?.ownNode && options.data.ownNodeRejection && (
            <p className="migrate-no-stay">It can't stay on {options.data.ownNode.name}: {describeRejection(options.data.ownNodeRejection, sent)}</p>
          )}
          {nodes.length === 0 && !own ? (
            <p>No node to show. Change the size or the constraints above to see nodes again.</p>
          ) : (
            <div role="radiogroup" aria-label="Node" className="migrate-choices">
              {own && (
                <Choice name="node" checked={stays} onChoose={() => setNodeId(own.nodeId)}
                  title={`${own.name} (stays here)`} detail={describeNode(own)} price={rate(own.hourlyRate)} />
              )}
              {nodes.length > 0 && (
                <Choice name="node" checked={!chosen} onChoose={() => setNodeId("")}
                  title="Another node, choose for me" detail="The best match at the moment of migrating" />
              )}
              {nodes.map((n) => (
                <Choice key={n.nodeId} name="node" checked={chosen?.nodeId === n.nodeId} onChoose={() => setNodeId(n.nodeId)}
                  title={n.name} detail={describeNode(n)} price={rate(n.hourlyRate)} />
              ))}
            </div>
          )}
          <MoreNodesForVm api={api} vmId={id} constraints={complete} size={isSize ? wanted : undefined} />
          {[own, ...nodes].some((n) => n?.countryConfirmed) && <AddressListCredit />}
        </section>

        {!stays && <section className="migration-card">
          <h2>4. When to switch over</h2>
          <div role="radiogroup" aria-label="When to switch over" className="migrate-choices">
            <Choice name="when" checked={!whenISaySo} onChoose={() => setWhenISaySo(false)}
              title="As soon as everything is ready" detail="The VM is shut down and started on the new node by itself." />
            <Choice name="when" checked={whenISaySo} onChoose={() => setWhenISaySo(true)}
              title="When I say so" detail="This VM's page shows when the copy is ready. The VM keeps running until you press Switch over." />
          </div>
        </section>}
      </div>

      <section className="migration-card migrate-summary">
        <h2>What will happen</h2>
        <ol>{whatHappens(stays, newSize, changed).map((step) => <li key={step}>{step}</li>)}</ol>
        <dl>
          <dt>Price now</dt><dd>{options.data ? rate(options.data.currentHourlyRate) : "…"}</dd>
          <dt>Price after</dt><dd>{priceAfter(nodes, chosen)}</dd>
          <dt>Files and passwords</dt><dd>stay</dd>
          <dt>Web address</dt><dd>stays</dd>
          <dt>Custom ports</dt><dd>{stays ? "stay" : "get new numbers"}</dd>
        </dl>
        {(newSize || !stays) && <p>If anything goes wrong, the VM starts again {stays ? "with its old size" : "as it was, where it was"}.</p>}
        {!!chosen?.breaks?.length && (
          <p role="status" className="migrate-no-stay">
            This VM belongs to a solution, and there this wouldn't hold any more: {chosen.breaks.join("; ")}. You can still do it.
          </p>
        )}
        {start.error && <p role="alert" className="migration-error">{start.error.message}</p>}
        <button
          type="button"
          className="btn-primary"
          disabled={(!own && nodes.length === 0) || !changed || !isSize || !!options.error || options.isPlaceholderData || start.isPending}
          onClick={() => start.mutate({ constraints: complete, size: wanted, nodeId: chosen?.nodeId, whenISaySo: !stays && whenISaySo }, { onSuccess: () => navigate(`/vms/${id}`) })}
        >
          {start.isPending ? "Starting…" : !stays ? "Start migration" : newSize ? "Change size and restart" : "Save rules"}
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
