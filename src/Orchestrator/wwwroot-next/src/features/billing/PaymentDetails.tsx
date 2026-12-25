import { useState } from "react";
import type { CSSProperties } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { credits, type DepositInfoResponse } from "./useBalance";
import { addUsdcToWallet } from "./paymentClient";

// Where credits are paid to and on which network. Closed until somebody wants to
// check it; shown on the Wallet page and in the Buy credits window.

const row: CSSProperties = { display: "flex", justifyContent: "space-between", gap: "var(--space-3)" };
const label: CSSProperties = { color: "var(--text-tertiary)", whiteSpace: "nowrap" };
const cancelled = (e: unknown) => ["ACTION_REJECTED", 4001].includes((e as { code?: string | number })?.code ?? "");

export function PaymentDetails({ info, payTo, symbol }: { info: DepositInfoResponse; payTo: string; symbol: string }) {
  const { wallet, getSigner } = useAuth();
  const [note, setNote] = useState("");

  async function copy() {
    const rows = [
      ["Paid to", payTo], ["Network", info.chainName], ["Token", `${symbol} ${info.usdcTokenAddress}`],
      ["Smallest purchase", credits(info.minDeposit)], ["Confirmations", info.requiredConfirmations],
    ];
    try {
      await navigator.clipboard.writeText(rows.map((r) => r.join("\t")).join("\r\n"));
      setNote("Copied");
    } catch { setNote("Your browser did not allow copying."); }
  }
  async function addToken() {
    setNote("");
    try {
      const added = await addUsdcToWallet(await getSigner(), info, symbol);
      setNote(added ? `${symbol} added to your wallet.` : `${symbol} may already be in your wallet.`);
    } catch (e) {
      setNote(cancelled(e) ? "Cancelled in wallet." : (e as Error).message || `Couldn't add ${symbol}.`);
    }
  }

  return (
    <details style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>
      <summary style={{ width: "fit-content", cursor: "pointer" }}>Payment details</summary>
      <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: "var(--space-3)" }}>
        <div style={row}>
          <span style={label}>Paid to</span>
          <span className="mono" style={{ wordBreak: "break-all", textAlign: "right" }}>
            {!payTo ? "—" : info.explorerUrl
              ? <a href={`${info.explorerUrl}/address/${payTo}`} target="_blank" rel="noreferrer" style={{ color: "var(--text-accent)" }}>{payTo}</a>
              : payTo}
          </span>
        </div>
        <div style={row}><span style={label}>Network</span><span>{info.chainName}</span></div>
        <div style={row}><span style={label}>Smallest purchase</span><span>{credits(info.minDeposit)}</span></div>
        <div style={row}><span style={label}>Confirmations</span><span>{info.requiredConfirmations}</span></div>
        <div style={{ display: "flex", alignItems: "center", gap: "var(--space-2)", marginTop: 4 }}>
          {wallet.kind === "connected" && (
            <button type="button" className="btn-ghost" style={{ fontSize: "var(--text-sm)" }} onClick={addToken}>Show {symbol} in my wallet</button>
          )}
          <span role="status" style={{ ...label, flex: 1, whiteSpace: "normal", textAlign: "right" }}>{note}</span>
          <button type="button" title="Copy" aria-label="Copy the payment details" onClick={copy}
            style={{ display: "inline-flex", padding: 6, border: 0, background: "transparent", color: "inherit", cursor: "pointer" }}>
            <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinejoin="round" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4V5a1 1 0 0 1 1-1h10v1" /></svg>
          </button>
        </div>
      </div>
    </details>
  );
}
