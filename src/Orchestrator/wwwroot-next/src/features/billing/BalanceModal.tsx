import { useState } from "react";
import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { credits, formatRunway, runwayDays, useBalance, useDepositInfo } from "./useBalance";
import { unitsText, useEarnings } from "./useEarnings";
import { EarnLink } from "../earn/EarnLink";
import { DepositModal, MoneyWindow, StatRow, modalBody, infoCard, bigBtn } from "./DepositModal";

// Compact balance popover from the sidebar card. Buying opens the shared
// DepositModal; withdrawing and full detail live at /wallet.

export function BalanceModal({ onClose }: { onClose: () => void }) {
  const { api, wallet } = useAuth();
  const { data: bal, isError } = useBalance(api);
  const { data: info } = useDepositInfo(api);
  const connected = wallet.kind === "connected";

  const { data: earnings } = useEarnings(info);

  const [depositOpen, setDepositOpen] = useState(false);

  const sym = bal?.tokenSymbol ?? "USDC";
  const days = runwayDays(bal?.balance, bal?.hourlyBurnRate);
  return (
    <>
      <MoneyWindow title="Credits" onClose={onClose}>
        <div style={modalBody}>
          <div style={{ textAlign: "center" }}>
            <div style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)", letterSpacing: "var(--track-eyebrow)", textTransform: "uppercase" }}>Available</div>
            <div style={{ display: "flex", alignItems: "baseline", justifyContent: "center", gap: 8, marginTop: 4 }}>
              <span style={{ fontSize: "var(--text-xl)", fontFamily: "var(--font-display)", fontWeight: 600 }}>{bal ? bal.balance.toFixed(2) : "—"}</span>
              <span style={{ color: "var(--text-secondary)" }}>credits</span>
            </div>
            {isError && !bal && <p role="alert" style={{ margin: "var(--space-2) 0 0", color: "var(--danger)", fontSize: "var(--text-sm)" }}>Couldn't load your credits.</p>}
          </div>

          <div style={infoCard}>
            <StatRow label="Runway" value={!bal ? "—" : days == null ? "No active spend" : formatRunway(days)} />
            {!!bal?.pendingDeposits && <StatRow label="Being confirmed" value={credits(bal.pendingDeposits.toFixed(2))} />}
            {connected && <StatRow label="Earnings ready to withdraw" value={earnings ? `${unitsText(earnings.available, earnings.decimals)} ${sym}` : "—"} />}
          </div>

          {connected ? (
            <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
              <button className="btn-primary" style={bigBtn} onClick={() => setDepositOpen(true)}>+ Buy credits</button>
              {!!earnings?.available && <Link className="btn-ghost" to="/wallet" onClick={onClose} style={{ ...bigBtn, justifyContent: "center" }}>Withdraw earnings</Link>}
            </div>
          ) : (
            <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)", textAlign: "center" }}>Connect your wallet to buy credits or withdraw earnings.</p>
          )}
          <EarnLink api={api} onClick={onClose} />

          <Link to="/wallet" onClick={onClose} style={{ color: "var(--accent)", fontSize: "var(--text-sm)", textAlign: "center" }}>View full wallet →</Link>
        </div>
      </MoneyWindow>

      {depositOpen && <DepositModal onClose={() => setDepositOpen(false)} />}
    </>
  );
}
