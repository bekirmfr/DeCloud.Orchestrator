import { useState } from "react";
import type { Api } from "../../api/client";
import { useSetNodeTerms, type OrchNode } from "./useNodes";
import { NODE_USES, isAccepted, nodeCount, termsToAccept, toggle, type AcceptedTerms, type NodeTerms, type NodeUse } from "./nodeTerms";
import "./nodeTerms.css";
import "./nodePage.css";

export function ConditionsLink({ url, children = "Hosting conditions ↗" }: { url: string; children?: string }) {
  return <a href={url} title={url} target="_blank" rel="noopener noreferrer">{children}</a>;
}

/** What one node asks of its customers. */
export function TermsList({ terms }: { terms: NodeTerms }) {
  return (
    <>
      {terms.forbidden.length > 0 && (
        <>
          <p>Not allowed here:</p>
          <ul>{NODE_USES.filter((u) => terms.forbidden.includes(u.use)).map((u) => <li key={u.use}>{u.name}</li>)}</ul>
        </>
      )}
      {terms.conditionsUrl && <span><ConditionsLink url={terms.conditionsUrl} /></span>}
    </>
  );
}

/** For a customer who chose this node: its terms, to accept all at once. */
export function AcceptNodeTerms({ terms, accepted, onChange }: {
  terms: NodeTerms; accepted: boolean; onChange: (accepted: boolean) => void;
}) {
  return (
    <div className="node-terms">
      <strong>This node has extra terms</strong>
      <TermsList terms={terms} />
      <label>
        <input type="checkbox" checked={accepted} onChange={(e) => onChange(e.target.checked)} />
        <span>I accept the terms of this node</span>
      </label>
    </div>
  );
}

/**
 * For a customer who leaves the choice of the node to us: how many more nodes would fit if
 * they accepted extra terms. Nothing at all when there are no such nodes.
 */
export function MoreNodesWithTerms({ fit, nodes, accepted, onChange }: {
  fit: number;                    // nodes that fit without accepting anything more
  nodes: NodeTerms[];             // the terms of the others
  accepted: AcceptedTerms;
  onChange: (accepted: AcceptedTerms) => void;
}) {
  if (nodes.length === 0) return null;
  const { uses, links } = termsToAccept(nodes);
  const more = nodes.filter((n) => isAccepted(n, accepted)).length;
  return (
    <details className="node-terms">
      <summary>
        {fit === 0
          ? `No node fits without extra terms. With them, ${nodeCount(nodes.length)} ${nodes.length === 1 ? "fits" : "fit"}.`
          : `${nodeCount(fit)} ${fit === 1 ? "fits" : "fit"}. ${nodes.length} more ${nodes.length === 1 ? "has" : "have"} extra terms.`}
      </summary>
      <p>
        Your VM won’t be placed on {nodes.length === 1 ? "that one unless you accept its" : `those ${nodes.length} unless you accept their`} terms.
        More nodes also means your VM is easier to rebuild if one fails.
      </p>
      {uses.map((u) => (
        <label key={u.use}>
          <input type="checkbox" checked={accepted.forbidden.includes(u.use)}
            onChange={() => onChange({ ...accepted, forbidden: toggle(accepted.forbidden, u.use) })} />
          <span>{u.promise} <span className="count">(needed for {nodeCount(u.count)})</span></span>
        </label>
      ))}
      {links.map((l) => (
        <label key={l.url}>
          <input type="checkbox" checked={accepted.conditionsUrls.includes(l.url)}
            onChange={() => onChange({ ...accepted, conditionsUrls: toggle(accepted.conditionsUrls, l.url) })} />
          <span>I accept these <ConditionsLink url={l.url}>hosting conditions ↗</ConditionsLink> <span className="count">(needed for {nodeCount(l.count)})</span></span>
        </label>
      ))}
      {more > 0 && <p role="status">Now {nodeCount(fit + more)} {fit + more === 1 ? "fits" : "fit"}.</p>}
    </details>
  );
}

/** For the owner: one switch for each use, and a link. */
export function NodeTermsForm({ api, node }: { api: Api; node: OrchNode }) {
  const [forbidden, setForbidden] = useState<NodeUse[]>(node.terms?.forbidden ?? []);
  const [link, setLink] = useState(node.terms?.conditionsUrl ?? "");
  const save = useSetNodeTerms(api, node.id);
  const change = (action: () => void) => { save.reset(); action(); };

  const conditionsUrl = link.trim() || null;
  const changed = conditionsUrl !== (node.terms?.conditionsUrl ?? null) ||
    [...forbidden].sort().join() !== [...(node.terms?.forbidden ?? [])].sort().join();

  return (
    <section className="card">
      <div className="card-h"><h2 className="card-title">What customers may do here</h2><span className="node-small">optional</span></div>
      <div className="node-card-body">
        <p className="node-note">
          Switch off what is not allowed on this node because you or your hosting provider forbids it.
          Customers must accept this before their VM can run here.
        </p>
        {!!node.vmsWithoutTerms && (
          <p role="status" className="node-warning">
            {node.vmsWithoutTerms === 1 ? "1 VM is" : `${node.vmsWithoutTerms} VMs are`} still here without having accepted these terms.
          </p>
        )}
        <div className="terms-switches">
          {NODE_USES.map(({ use, name }) => {
            const allowed = !forbidden.includes(use);
            return (
              <label key={use} className="terms-switch">
                <span>{name}</span>
                <span className={allowed ? "" : "off"}>
                  {allowed ? "Allowed" : "Forbidden"}
                  <input type="checkbox" role="switch" aria-label={`${name} allowed`} checked={allowed}
                    onChange={() => change(() => setForbidden(toggle(forbidden, use)))} />
                </span>
              </label>
            );
          })}
        </div>
        <div className="terms-save">
          <label className="field">
            <span>Link to your hosting provider's conditions</span>
            <input type="url" value={link} placeholder="https://" onChange={(e) => change(() => setLink(e.target.value))} />
          </label>
          {save.isSuccess && <span role="status" style={{ color: "var(--success)", fontSize: "var(--text-sm)" }}>Saved</span>}
          <button type="button" className="btn-primary" disabled={save.isPending || !changed}
            onClick={() => save.mutate({ forbidden, conditionsUrl })}>
            {save.isPending ? "Saving…" : "Save terms"}
          </button>
        </div>
        {save.error && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)" }}>{save.error.message}</p>}
        <p className="node-small">
          Customers who are already here have 24 hours to accept new terms. After that, their VM is moved as soon as another node fits.
        </p>
      </div>
    </section>
  );
}
