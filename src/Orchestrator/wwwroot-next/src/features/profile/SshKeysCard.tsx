import { useState, type CSSProperties } from "react";
import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";
import { keyComment, keyProblem, useAddSshKey, useRemoveSshKey, type SshKeySummary } from "./sshKeys";

const small: CSSProperties = { color: "var(--text-secondary)", fontSize: "var(--text-sm)", margin: 0 };

export function SshKeysCard({ api, keys, style }: { api: Api; keys: SshKeySummary[]; style: CSSProperties }) {
  const add = useAddSshKey(api);
  const remove = useRemoveSshKey(api);
  const [adding, setAdding] = useState(false);
  const [name, setName] = useState("");
  const [publicKey, setPublicKey] = useState("");
  const [problem, setProblem] = useState<string | null>(null);
  const error = problem ?? ((add.error ?? remove.error) as AppError | null)?.message;

  function reset() {
    setProblem(null); add.reset(); remove.reset();
  }

  function close() {
    reset(); setAdding(false); setName(""); setPublicKey("");
  }

  function onSave() {
    reset();
    const wrong = keyProblem(publicKey);
    if (wrong) return setProblem(wrong);
    add.mutate({ name: name.trim() || keyComment(publicKey) || "SSH key", publicKey: publicKey.trim() }, { onSuccess: close });
  }

  function onRemove(key: SshKeySummary) {
    if (!window.confirm(`Remove "${key.name}"? New VMs won't get it. VMs that already have it keep it.`)) return;
    reset();
    remove.mutate(key.id);
  }

  return (
    <section style={{ ...style, gap: "var(--space-3)" }}>
      <h2 style={{ margin: 0, fontFamily: "var(--font-display)", fontSize: "var(--text-md)", fontWeight: 600 }}>SSH keys</h2>
      <p style={small}>Log in to your VMs without a password. New VMs get all keys in this list.</p>

      {keys.map((k) => (
        <div key={k.id} style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 12, borderTop: "1px solid var(--border-subtle)", paddingTop: "var(--space-3)" }}>
          <div style={{ minWidth: 0 }}>
            <div style={{ fontWeight: "var(--fw-medium)", overflowWrap: "anywhere" }}>{k.name}</div>
            <div style={{ fontFamily: "var(--font-mono)", fontSize: 12, color: "var(--text-tertiary)", overflowWrap: "anywhere" }}>{k.fingerprint}</div>
            <div style={{ fontSize: "var(--text-xs)", color: "var(--text-tertiary)" }}>Added {new Date(k.createdAt).toLocaleDateString()}</div>
          </div>
          <button type="button" className="btn-ghost" style={{ padding: "2px 8px", fontSize: 12, color: "var(--danger)", borderColor: "var(--danger)" }}
            onClick={() => onRemove(k)} disabled={remove.isPending}>Remove</button>
        </div>
      ))}

      {adding ? (
        <>
          <label className="field">
            <span>Public key</span>
            <textarea rows={4} value={publicKey} onChange={(e) => { reset(); setPublicKey(e.target.value); }} spellCheck={false} autoComplete="off"
              placeholder="ssh-ed25519 AAAA… anna@laptop" style={{ fontFamily: "var(--font-mono)", fontSize: 12.5 }} />
          </label>
          <label className="field">
            <span>Name (optional)</span>
            <input value={name} onChange={(e) => setName(e.target.value)} maxLength={60} placeholder={keyComment(publicKey) || "My laptop"} />
          </label>
          <p style={small}>
            No key yet? Run <code>ssh-keygen -t ed25519</code> in your terminal, then paste the content of the file that ends with <code>.pub</code>.
          </p>
          <div style={{ display: "flex", gap: 8 }}>
            <button type="button" className="btn-primary" onClick={onSave} disabled={!publicKey.trim() || add.isPending}>{add.isPending ? "Saving…" : "Save key"}</button>
            <button type="button" className="btn-ghost" onClick={close}>Cancel</button>
          </div>
        </>
      ) : (
        <button type="button" className="btn-ghost" style={{ alignSelf: "start" }} onClick={() => { reset(); setAdding(true); }}>Add a key</button>
      )}
      {error && <p role="alert" style={{ ...small, color: "var(--danger)" }}>{error}</p>}
    </section>
  );
}
