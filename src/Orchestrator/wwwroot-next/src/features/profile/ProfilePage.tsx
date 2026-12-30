import type { CSSProperties, ReactNode } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { useProfile, statusLabel } from "./useProfile";
import { ConnectedAccountCard } from "./ConnectedAccount";
import { SshKeysCard } from "./SshKeysCard";
import { avatarGradient } from "./avatar";

// Phase 6 · Profile page. Identity and key/VM counts.
// GET /api/user/me for everything except roles, which come from the session.

const card: CSSProperties = {
  padding: "var(--space-4)", border: "1px solid var(--border)", borderRadius: "var(--radius)",
  background: "var(--surface-1)", display: "flex", flexDirection: "column", gap: "var(--space-2)",
};
const dt = (iso?: string) => (iso ? new Date(iso).toLocaleString() : "—");

function KV({ k, v }: { k: string; v: ReactNode }) {
  return (
    <div style={{ display: "flex", gap: 8, fontSize: "var(--text-sm)" }}>
      <span style={{ color: "var(--text-tertiary)", minWidth: 120 }}>{k}</span>
      <span style={{ color: "var(--text-secondary)" }}>{v}</span>
    </div>
  );
}

export function ProfilePage() {
  const { api, session } = useAuth();
  const { data: p, isLoading, isError } = useProfile(api);
  const roles = session.kind === "authenticated" || session.kind === "uncertain" ? session.user.roles : [];

  if (isLoading) return <p style={{ color: "var(--text-secondary)" }}>Loading…</p>;
  if (isError || !p) return <p style={{ color: "var(--danger)" }}>Couldn't load your profile.</p>;

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 720 }}>
      <div style={{ display: "flex", gap: "var(--space-3)", alignItems: "center" }}>
        <span style={{ width: 56, height: 56, borderRadius: "50%", background: avatarGradient(p.walletAddress), flexShrink: 0 }} />
        <div style={{ minWidth: 0 }}>
          <h1 style={{ margin: 0 }}>{p.displayName || "Profile"}</h1>
          <div style={{ fontFamily: "var(--font-mono)", color: "var(--text-tertiary)", fontSize: "var(--text-sm)", wordBreak: "break-all" }}>{p.walletAddress}</div>
        </div>
      </div>

      <section style={card}>
        <KV k="Status" v={statusLabel(p.status)} />
        <KV k="Roles" v={roles.length ? roles.join(", ") : "User"} />
        <KV k="Joined" v={dt(p.createdAt)} />
        <KV k="Last login" v={dt(p.lastLoginAt)} />
        <KV k="Virtual machines" v={`${p.runningVms ?? 0} running · ${p.totalVms ?? 0} total`} />
      </section>

      <ConnectedAccountCard api={api} style={card} />
      <SshKeysCard api={api} keys={p.sshKeys ?? []} style={card} />
    </div>
  );
}
