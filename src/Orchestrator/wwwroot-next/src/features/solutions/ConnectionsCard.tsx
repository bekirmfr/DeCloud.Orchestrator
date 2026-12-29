import { useState } from "react";
import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { useVm, type VmDetail } from "../vms/useVms";
import { normalizeStatus } from "../vms/vmStatus";
import {
  connectDesign, describeLineState, describePort, hasWork, protocolsOf, useDeployTogether, useRunningVms, useSolutionCheck,
  type SolutionLine, type SolutionView,
} from "./solutions";
import "./solutions.css";

/** On a VM's page: which other VMs it may reach, which may reach it, and a way to add one. */
export function ConnectionsCard({ vm, solutions }: { vm: VmDetail; solutions: SolutionView[] }) {
  const [adding, setAdding] = useState(false);
  const lines = solutions.flatMap(({ solution, health }) => {
    const name = solution.parts.find((p) => p.vmId === vm.id)?.name;
    return health.lines.filter((l) => l.from === name || l.to === name)
      .map((line) => ({ line, solution, out: line.from === name }));
  });
  const running = normalizeStatus(vm.status) === "Running";
  const calls = lines.some((l) => l.out && l.line.state !== "planned");
  return (
    <>
      {lines.length === 0 && !adding && <p className="solution-note">Let this VM reach a port of another of your VMs, encrypted and without opening it to the internet.</p>}
      <ul className="solution-rows">
        {lines.map(({ line, solution, out }) => (
          <li key={`${solution.id} ${line.from} ${line.to} ${line.port} ${line.protocol} ${line.state}`}>
            <div>
              {out ? `Reaches ${line.to}` : `${line.from} reaches this VM`}, {describePort(line)}
              {out && line.address && <div className="solution-note"><code>{line.address}:{line.port}</code></div>}
              <div className={line.problem ? "solution-bad" : "solution-note"}>{describeLineState(line)}</div>
            </div>
            <Link to={`/solutions/${solution.id}`} className="btn-ghost">Manage</Link>
          </li>
        ))}
      </ul>
      {calls && (
        <p className="solution-note">
          Your programs find the addresses, and the login where the other VM made one, in <code>/etc/decloud/connections.env</code> (readable by root).
        </p>
      )}
      {adding
        ? <Connect vm={vm} onClose={() => setAdding(false)} />
        : running && <button className="btn-ghost" style={{ marginTop: 12 }} onClick={() => setAdding(true)}>Connect to another VM</button>}
    </>
  );
}

function Connect({ vm, onClose }: { vm: VmDetail; onClose: () => void }) {
  const { api } = useAuth();
  const { data: running } = useRunningVms(api);
  const others = running?.filter((v) => v.id !== vm.id);
  const [targetId, setTargetId] = useState("");
  const [choice, setChoice] = useState("");          // a port that the other VM names, or "" for a typed one
  const [typed, setTyped] = useState("");
  const [typedProtocol, setTypedProtocol] = useState<SolutionLine["protocol"]>("tcp");
  const connect = useDeployTogether(api);

  const target = others?.find((v) => v.id === targetId);
  const { data: detail } = useVm(api, targetId);
  const services = detail?.vm.id === targetId ? (detail.vm.services ?? []).filter((s) => s.port) : [];
  const service = services.find((s) => String(s.port) === choice);
  const port = Number(service?.port ?? typed);
  const design = target && Number.isInteger(port) && port > 0 && port < 65536
    ? connectDesign(vm, target, port, service ? protocolsOf(service.protocol) : [typedProtocol]) : null;
  const check = useSolutionCheck(api, design);
  const plan = design ? check.data : undefined;
  const problems = plan && !plan.fits ? plan.parts.flatMap((p) => p.problems.map((q) => `${p.name}: ${q.reason}`)) : [];

  if (others?.length === 0) return <p className="solution-note">You have no other running VM.</p>;
  return (
    <form className="solution-connect" onSubmit={(e) => {
      e.preventDefault();
      if (design && plan) connect.mutate({ design, check: plan }, { onSuccess: onClose });
    }}>
      <label className="field">
        <span>Let this VM reach</span>
        <select value={targetId} onChange={(e) => { setTargetId(e.target.value); setChoice(""); }}>
          <option value="">Choose a VM</option>
          {others?.map((v) => <option key={v.id} value={v.id}>{v.name}</option>)}
        </select>
      </label>
      {services.length > 0 && (
        <label className="field">
          <span>Port</span>
          <select value={choice} onChange={(e) => setChoice(e.target.value)}>
            <option value="">Another port</option>
            {services.map((s) => <option key={s.port} value={String(s.port)}>{s.name} ({s.port})</option>)}
          </select>
        </label>
      )}
      {target && !service && (
        <div className="solution-port">
          <label className="field"><span>Port number</span>
            <input inputMode="numeric" value={typed} onChange={(e) => setTyped(e.target.value.trim())} placeholder="8080" /></label>
          <label className="field"><span>Protocol</span>
            <select value={typedProtocol} onChange={(e) => setTypedProtocol(e.target.value as SolutionLine["protocol"])}>
              <option value="tcp">TCP</option><option value="udp">UDP</option>
            </select></label>
        </div>
      )}
      {target && (
        <p className="solution-note">
          Only this VM gets in, and only to this port. The program there has to listen on all addresses, not just on 127.0.0.1. Both VMs keep running.
        </p>
      )}
      {problems.map((p) => <p key={p} className="solution-bad">{p}</p>)}
      {(connect.error ?? check.error) && <p role="alert" className="solution-error">{(connect.error ?? check.error)!.message}</p>}
      <div className="solution-actions">
        <button className="btn-primary" type="submit"
          disabled={!plan?.fits || hasWork(plan) || check.isPlaceholderData || connect.isPending}>
          {connect.isPending ? "Connecting…" : "Connect"}
        </button>
        <button className="btn-ghost" type="button" onClick={onClose}>Cancel</button>
      </div>
    </form>
  );
}
