import { useState } from "react";
import type { CSSProperties, ReactNode } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import { useBalance, useFreshDepositInfo } from "./useBalance";
import { buyCredits, readWalletUsdc, type TxProgress } from "./paymentClient";

// Shared, polished deposit modal — used by the Wallet page and the sidebar
// balance modal. Structure mirrors the legacy deposit modal (info card → amount
// → prominent action), styled with the app's tokens.

const rejected = (e: unknown) => {
  const c = (e as { code?: unknown })?.code;
  return c === "ACTION_REJECTED" || c === 4001;
};

export const overlay: CSSProperties = { position: "fixed", inset: 0, background: "rgba(0,0,0,0.65)", display: "flex", alignItems: "center", justifyContent: "center", padding: "var(--space-4)", zIndex: 60 };
export const modalCard: CSSProperties = { background: "var(--surface-1)", border: "1px solid var(--border)", borderRadius: "var(--radius-card)", width: "100%", maxWidth: 440, overflow: "hidden", boxShadow: "0 20px 60px rgba(0,0,0,0.5)" };
export const modalHead: CSSProperties = { display: "flex", alignItems: "center", justifyContent: "space-between", padding: "var(--space-4)", borderBottom: "1px solid var(--border-subtle)" };
export const modalBody: CSSProperties = { padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-4)" };
export const infoCard: CSSProperties = { background: "var(--surface-2)", borderRadius: "var(--radius)", padding: "var(--space-3) var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-2)" };
const infoRow: CSSProperties = { display: "flex", justifyContent: "space-between", alignItems: "center", gap: "var(--space-3)", fontSize: "var(--text-sm)" };
const infoLabel: CSSProperties = { color: "var(--text-tertiary)" };
const pill: CSSProperties = { fontFamily: "var(--font-mono)", color: "var(--accent)", background: "rgba(0,0,0,0.28)", padding: "3px 8px", borderRadius: "var(--radius-sm)", fontSize: "var(--text-sm)" };
export const inputStyle: CSSProperties = { width: "100%", boxSizing: "border-box", padding: "var(--space-3)", fontSize: "var(--text-lg)", fontFamily: "var(--font-mono)", background: "var(--surface-2)", border: "1px solid var(--border)", borderRadius: "var(--radius)", color: "var(--text-primary)" };
export const bigBtn: CSSProperties = { width: "100%", padding: "12px", fontSize: "var(--text-md)", fontWeight: 600 };

export function ModalHeader({ icon, title, onClose, busy }: { icon: string; title: string; onClose: () => void; busy?: boolean }) {
  return (
    <div style={modalHead}>
      <strong style={{ fontSize: "var(--text-lg)", display: "flex", alignItems: "center", gap: 8 }}><span>{icon}</span>{title}</strong>
      <button className="btn-ghost" disabled={busy} onClick={onClose} aria-label="Close" style={{ fontSize: "var(--text-lg)", lineHeight: 1 }}>✕</button>
    </div>
  );
}

export function DepositModal({ onClose }: { onClose: () => void }) {
  const { api, wallet, getSigner } = useAuth();
  const qc = useQueryClient();
  const { info, fresh, failed } = useFreshDepositInfo(api);
  const { data: bal } = useBalance(api);
  const sym = bal?.tokenSymbol ?? "USDC";
  const connected = wallet.kind === "connected";

  const { data: walletUsdc } = useQuery({
      queryKey: ["wallet-usdc", info?.usdcTokenAddress, connected ? wallet.address : null],
      queryFn: async () => readWalletUsdc(await getSigner(), info!),
      enabled: !!info && connected,
      staleTime: 15_000,
  });

  const [amount, setAmount] = useState("");
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const [doneTx, setDoneTx] = useState<string | null>(null);

  const payTo = (fresh && info?.companyWalletAddress) || "";
  // Say why the button is off, instead of leaving it grey without a word.
  const blocked = failed ? "The server did not answer. Close this window and try again."
    : fresh && !payTo ? "Credits cannot be bought right now: the server has no wallet to pay to."
    : null;
  const shortAddr = payTo ? `${payTo.slice(0, 10)}…${payTo.slice(-8)}` : "";
  const txUrl = info && doneTx ? `${info.explorerUrl}/tx/${doneTx}` : undefined;

  async function onDeposit() {
    if (!info) return;
    setBusy(true); setErr(null); setProgress(null); setDoneTx(null);
    try {
      const { txHash } = await buyCredits(await getSigner(), info, amount.trim(), (p: TxProgress) => setProgress(p.message));
      setDoneTx(txHash); setAmount(""); setProgress(null);
      qc.invalidateQueries({ queryKey: ["balance"] });
      qc.invalidateQueries({ queryKey: ["onchain-balances"] });
      qc.invalidateQueries({ queryKey: ["wallet-usdc"] });
    } catch (e) {
      setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Purchase failed.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <div onClick={() => !busy && onClose()} style={overlay}>
      <div onClick={(e) => e.stopPropagation()} style={modalCard}>
        <ModalHeader icon="💰" title="Buy credits" onClose={onClose} busy={busy} />
        <div style={modalBody}>
          {info && (
            <div style={infoCard}>
              {connected && (
                <div style={infoRow}><span style={infoLabel}>In your wallet</span><strong className="mono">{(walletUsdc ?? 0).toFixed(2)} {sym}</strong></div>
              )}
              <div style={infoRow}><span style={infoLabel}>Network</span><strong>{info.chainName}</strong></div>
              <div style={infoRow}><span style={infoLabel}>Paid to</span>
                {!payTo ? <span style={infoLabel}>{blocked ? "—" : "Checking…"}</span> : info.explorerUrl
                  ? <a href={`${info.explorerUrl}/address/${payTo}`} target="_blank" rel="noreferrer" style={pill}>{shortAddr}</a>
                  : <code style={pill}>{shortAddr}</code>}
              </div>
              <div style={infoRow}><span style={infoLabel}>Smallest purchase</span><strong>{info.minDeposit} {sym}</strong></div>
            </div>
          )}

          <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
            Credits pay for your VMs on DeCloud. They cannot be paid out again or sent to someone else.
          </p>

          <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
            <label style={{ fontSize: "var(--text-sm)", fontWeight: "var(--fw-medium)" }}>Amount ({sym})</label>
            <input type="number" min={info?.minDeposit} step="any" placeholder="10.00" value={amount} disabled={busy || !info}
              onChange={(e) => setAmount(e.target.value)} style={inputStyle} />
          </div>

          {doneTx ? (
            <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
              <p style={{ margin: 0, color: "var(--success)", fontWeight: "var(--fw-medium)" }}>✓ Payment confirmed. Your credits appear in about a minute.</p>
              {txUrl && <a href={txUrl} target="_blank" rel="noreferrer" style={{ color: "var(--accent)", fontSize: "var(--text-sm)" }}>View transaction ↗</a>}
              <button className="btn-ghost" style={{ ...bigBtn, marginTop: 4 }} onClick={onClose}>Done</button>
            </div>
          ) : (
            <button className="btn-primary" style={bigBtn} disabled={busy || !info || !payTo || !amount.trim()} onClick={onDeposit}>
              {busy ? "Working…" : "Buy credits"}
            </button>
          )}

          {blocked && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)", textAlign: "center" }}>{blocked}</p>}
          {progress && <p style={{ margin: 0, color: "var(--text-accent)", fontSize: "var(--text-sm)", textAlign: "center" }}>{progress}</p>}
          {err && <p style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)", textAlign: "center" }}>{err}</p>}
        </div>
      </div>
    </div>
  );
}

// Small helper so callers can render a labelled stat row consistently.
export function StatRow({ label, value, tone }: { label: string; value: ReactNode; tone?: string }) {
  return (
    <div style={infoRow}>
      <span style={infoLabel}>{label}</span>
      <span style={{ color: tone ?? "var(--text-secondary)" }}>{value}</span>
    </div>
  );
}
