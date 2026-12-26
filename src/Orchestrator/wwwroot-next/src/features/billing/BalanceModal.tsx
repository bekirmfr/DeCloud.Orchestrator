import { useState } from "react";
import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { credits, formatRunway, runwayDays, useBalance, useDepositInfo } from "./useBalance";
import { unitsText, useEarnings } from "./useEarnings";
import { DepositModal, ModalHeader, StatRow, overlay, modalCard, modalBody, infoCard, bigBtn } from "./DepositModal";

// Compact balance popover from the sidebar card. Buying opens the shared
// DepositModal; withdrawing and full detail live at /wallet.

export function BalanceModal({ onClose }: { onClose: () => void }) {
  const { api, wallet } = useAuth();
  const { data: bal } = useBalance(api);
  const { data: info } = useDepositInfo(api);
  const connected = wallet.kind === "connected";

  const { data: earnings } = useEarnings(info);

  const [depositOpen, setDepositOpen] = useState(false);

  const sym = bal?.tokenSymbol ?? "USDC";
  const days = runwayDays(bal?.balance, bal?.hourlyBurnRate);
  // Ready now, wherever it is; the Wallet page withdraws it.
  const ready = earnings && (earnings.payouts?.available ?? 0n) + earnings.inOldContract;

  return (
    <>
      <div onClick={onClose} style={overlay}>
        <div onClick={(e) => e.stopPropagation()} style={modalCard}>
          <ModalHeader title="Credits" onClose={onClose} />
          <div style={modalBody}>
            <div style={{ textAlign: "center" }}>
              <div style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)", letterSpacing: "var(--track-eyebrow)", textTransform: "uppercase" }}>Available</div>
              <div style={{ display: "flex", alignItems: "baseline", justifyContent: "center", gap: 8, marginTop: 4 }}>
                <span style={{ fontSize: "var(--text-xl)", fontFamily: "var(--font-display)", fontWeight: 600 }}>{(bal?.balance ?? 0).toFixed(2)}</span>
                <span style={{ color: "var(--text-secondary)" }}>credits</span>
              </div>
            </div>

            <div style={infoCard}>
              <StatRow label="Runway" value={days == null ? "No active spend" : formatRunway(days)} />
              {!!bal?.pendingDeposits && <StatRow label="Being confirmed" value={credits(bal.pendingDeposits.toFixed(2))} />}
              {connected && <StatRow label="Earnings ready to withdraw" value={ready == null ? "—" : `${unitsText(ready, earnings!.decimals)} ${sym}`} />}
            </div>

            {connected ? (
              <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
                <button className="btn-primary" style={bigBtn} onClick={() => setDepositOpen(true)}>+ Buy credits</button>
                {!!ready && <Link className="btn-ghost" to="/wallet" onClick={onClose} style={{ ...bigBtn, justifyContent: "center" }}>Withdraw earnings</Link>}
              </div>
            ) : (
              <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)", textAlign: "center" }}>Connect your wallet to buy credits or withdraw earnings.</p>
            )}

            <Link to="/wallet" onClick={onClose} style={{ color: "var(--accent)", fontSize: "var(--text-sm)", textAlign: "center" }}>View full wallet →</Link>
          </div>
        </div>
      </div>

      {depositOpen && <DepositModal onClose={() => setDepositOpen(false)} />}
    </>
  );
}
