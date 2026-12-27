import { useState } from "react";
import type { CSSProperties, ReactNode } from "react";
import * as Dialog from "@radix-ui/react-dialog";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import { credits, formatRunway, runwayDays, useBalance, useFreshDepositInfo } from "./useBalance";
import { buyCredits, readWalletUsdc, type TxProgress } from "./paymentClient";
import { PaymentDetails } from "./PaymentDetails";

// Buying credits: how many, what they cost, how to pay. Used by the Wallet page,
// the balance window and the deploy page.

export const rejected = (e: unknown) => {
  const c = (e as { code?: unknown })?.code;
  return c === "ACTION_REJECTED" || c === 4001;
};

const overlay: CSSProperties = { position: "fixed", inset: 0, background: "rgba(0,0,0,0.65)", display: "flex", alignItems: "center", justifyContent: "center", padding: "var(--space-4)", zIndex: 60 };
const modalCard: CSSProperties = { background: "var(--surface-1)", border: "1px solid var(--border)", borderRadius: "var(--radius-card)", width: "100%", maxWidth: 440, maxHeight: "100%", overflow: "auto", boxShadow: "0 20px 60px rgba(0,0,0,0.5)" };
const modalHead: CSSProperties = { display: "flex", alignItems: "center", justifyContent: "space-between", padding: "var(--space-4)", borderBottom: "1px solid var(--border-subtle)" };
export const modalBody: CSSProperties = { padding: "var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-4)" };
export const infoCard: CSSProperties = { background: "var(--surface-2)", borderRadius: "var(--radius)", padding: "var(--space-3) var(--space-4)", display: "flex", flexDirection: "column", gap: "var(--space-2)" };
const infoRow: CSSProperties = { display: "flex", justifyContent: "space-between", alignItems: "center", gap: "var(--space-3)", fontSize: "var(--text-sm)" };
const infoLabel: CSSProperties = { color: "var(--text-tertiary)" };
export const inputStyle: CSSProperties = { width: "100%", boxSizing: "border-box", padding: "var(--space-3)", fontSize: "var(--text-lg)", fontFamily: "var(--font-mono)", background: "var(--surface-2)", border: "1px solid var(--border)", borderRadius: "var(--radius)", color: "var(--text-primary)" };
export const fieldLabel: CSSProperties = { display: "flex", flexDirection: "column", gap: "var(--space-2)", fontSize: "var(--text-sm)", fontWeight: "var(--fw-medium)", color: "var(--text-secondary)" };
export const inputSuffix: CSSProperties = { position: "absolute", right: "var(--space-3)", top: "50%", transform: "translateY(-50%)", color: "var(--text-secondary)", fontWeight: "var(--fw-regular)", pointerEvents: "none" };
const payOption: CSSProperties = { display: "flex", alignItems: "center", gap: "var(--space-3)", padding: "var(--space-3)", border: "1px solid var(--accent)", borderRadius: "var(--radius)", background: "var(--accent-soft)", fontSize: "var(--text-sm)", cursor: "pointer" };
export const bigBtn: CSSProperties = { width: "100%", padding: "12px", fontSize: "var(--text-md)", fontWeight: 600 };

/** A window about money: closes on Escape and on a click beside it, but not while a payment is running. */
export function MoneyWindow({ title, onClose, busy, children }: { title: string; onClose: () => void; busy?: boolean; children: ReactNode }) {
  return (
    <Dialog.Root open onOpenChange={(open) => { if (!open && !busy) onClose(); }}>
      <Dialog.Overlay style={overlay}>
        <Dialog.Content aria-describedby={undefined} style={modalCard}
          // Start in the amount field when there is one, not on the close button.
          onOpenAutoFocus={(e) => {
            const input = (e.currentTarget as HTMLElement).querySelector("input");
            if (input) { e.preventDefault(); input.focus(); }
          }}>
          <ModalHeader title={title} onClose={onClose} busy={busy} />
          {children}
        </Dialog.Content>
      </Dialog.Overlay>
    </Dialog.Root>
  );
}

function ModalHeader({ title, onClose, busy }: { title: string; onClose: () => void; busy?: boolean }) {
  return (
    <div style={modalHead}>
      <Dialog.Title asChild><strong style={{ fontSize: "var(--text-lg)" }}>{title}</strong></Dialog.Title>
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
  const txUrl = info?.explorerUrl && doneTx ? `${info.explorerUrl}/tx/${doneTx}` : undefined;

  const wanted = Number(amount) || 0;
  // One credit costs one USDC. What is shown is exactly what the wallet is asked to send.
  const cost = wanted.toFixed(2);
  const tooFew = wanted > 0 && !!info && Number(cost) < info.minDeposit;
  const days = wanted > 0 ? runwayDays(wanted, bal?.hourlyBurnRate) : null;
  const hint = tooFew ? `The smallest purchase is ${credits(info!.minDeposit)}.`
    : days != null ? `${formatRunway(days)} more at your current usage`
    : null;

  async function onPay() {
    if (!info) return;
    setBusy(true); setErr(null); setProgress(null); setDoneTx(null);
    try {
      const { txHash } = await buyCredits(await getSigner(), info, cost, (p: TxProgress) => setProgress(p.message));
      setDoneTx(txHash); setProgress(null);
      qc.invalidateQueries({ queryKey: ["balance"] });
      qc.invalidateQueries({ queryKey: ["onchain-balances"] });
      qc.invalidateQueries({ queryKey: ["wallet-usdc"] });
    } catch (e) {
      setProgress(null);
      setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Purchase failed.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <MoneyWindow title="Buy credits" onClose={onClose} busy={busy}>
      {doneTx ? (
        <div style={modalBody}>
          <p style={{ margin: 0, color: "var(--success)", fontWeight: "var(--fw-medium)" }}>✓ Payment confirmed. Your {credits(cost)} appear in about a minute.</p>
          {txUrl && <a href={txUrl} target="_blank" rel="noreferrer" style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>View transaction ↗</a>}
          <button className="btn-ghost" style={bigBtn} onClick={onClose}>Done</button>
        </div>
      ) : (
        <div style={modalBody}>
          <label style={fieldLabel}>
            How many credits?
            <span style={{ position: "relative" }}>
              <input type="number" min={info?.minDeposit} step="0.01" placeholder="50" value={amount} disabled={busy}
                onChange={(e) => setAmount(e.target.value)} style={{ ...inputStyle, paddingRight: 90 }} />
              <span style={inputSuffix}>credits</span>
            </span>
            {hint && <span style={{ color: tooFew ? "var(--warning)" : "var(--text-tertiary)", fontSize: "var(--text-xs)", fontWeight: "var(--fw-regular)" }}>{hint}</span>}
          </label>

          <div style={infoCard}>
            <div style={infoRow}><span style={infoLabel}>1 credit</span><span>1.00 USD</span></div>
            <div style={infoRow}><span style={infoLabel}>You pay</span><strong style={{ fontSize: "var(--text-md)" }}>{wanted > 0 ? `${cost} ${sym}` : "—"}</strong></div>
          </div>

          <fieldset disabled={busy} style={{ margin: 0, padding: 0, border: 0, minWidth: 0 }}>
            <legend style={{ ...fieldLabel, display: "block", padding: 0, marginBottom: "var(--space-2)" }}>Pay with</legend>
            <label style={payOption}>
              <input type="radio" name="pay-with" defaultChecked style={{ accentColor: "var(--accent)" }} />
              <span>
                <span style={{ display: "block" }}>Crypto</span>
                <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
                  {sym}{info ? ` on ${info.chainName}` : ""}, from your wallet{walletUsdc != null ? ` (${walletUsdc.toFixed(2)} available)` : ""}
                </span>
              </span>
            </label>
          </fieldset>

          <button className="btn-primary" style={bigBtn} disabled={busy || !payTo || wanted <= 0 || tooFew} onClick={onPay}>
            {busy ? "Working…" : wanted > 0 ? `Pay ${cost} ${sym}` : "Pay"}
          </button>

          {blocked && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)", textAlign: "center" }}>{blocked}</p>}
          {progress && <p style={{ margin: 0, color: "var(--text-accent)", fontSize: "var(--text-sm)", textAlign: "center" }}>{progress}</p>}
          {err && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)", textAlign: "center" }}>{err}</p>}

          <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
            Credits pay for your VMs on DeCloud. They cannot be paid out again or sent to someone else.
          </p>
          {info && <PaymentDetails info={info} payTo={payTo} symbol={sym} />}
        </div>
      )}
    </MoneyWindow>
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
