import { useState } from "react";

export interface Login { username: string; password: string }

/** Asks for the VM login before the terminal and the file browser connect. */
export function ConnectForm({ via, last, onConnect }: { via: string; last: Login | null; onConnect: (login: Login) => void }) {
  const [username, setUsername] = useState(last?.username ?? "root");
  const [password, setPassword] = useState(last?.password ?? "");
  const connect = () => { if (password) onConnect({ username, password }); };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)", maxWidth: 420 }}>
      <p style={{ margin: 0, color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
        Connect over {via} (password auth). Reveal the VM password on the VM page if you need it.
      </p>
      <label className="field">
        <span>Username</span>
        <input value={username} onChange={(e) => setUsername(e.target.value)} />
      </label>
      <label className="field">
        <span>Password</span>
        <input type="password" value={password} onChange={(e) => setPassword(e.target.value)}
          onKeyDown={(e) => { if (e.key === "Enter") connect(); }} />
      </label>
      <button className="btn-primary" disabled={!password} onClick={connect} style={{ alignSelf: "start" }}>
        Connect
      </button>
    </div>
  );
}

/** Why the connection ended, with the way back to the form. */
export function Disconnected({ reason, onReconnect }: { reason: string; onReconnect?: () => void }) {
  return (
    <div role="alert" style={{ display: "flex", gap: "var(--space-3)", alignItems: "center", flexWrap: "wrap", color: "var(--danger)", fontSize: "var(--text-sm)" }}>
      <span>{reason}</span>
      {onReconnect && <button className="btn-ghost" onClick={onReconnect} style={{ fontSize: "var(--text-sm)" }}>Connect again</button>}
    </div>
  );
}
