import { useState } from "react";
import { formatUnits } from "ethers";
import { useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import type { DepositInfoResponse } from "./useBalance";
import { toUnits, withdrawEarnings, withdrawable, type PayoutEarnings } from "./paymentClient";
import { unitsText } from "./useEarnings";
import { ModalHeader, StatRow, bigBtn, fieldLabel, infoCard, inputStyle, inputSuffix, modalBody, modalCard, overlay, rejected } from "./DepositModal";

// Withdrawing earnings: all that can be taken now, or a part of it.

export function WithdrawModal({ info, earnings, decimals, symbol, onClose }: {
  info: DepositInfoResponse; earnings: PayoutEarnings; decimals: number; symbol: string; onClose: () => void;
}) {
  const { getSigner } = useAuth();
  const qc = useQueryClient();
  const most = withdrawable(earnings);
  const limited = earnings.available > earnings.leftToday;
  const money = (units: bigint) => `${unitsText(units, decimals)} ${symbol}`;

  // Every digit, so that "all" leaves nothing behind.
  const [amount, setAmount] = useState(() => formatUnits(most, decimals).replace(/\.0$/, ""));
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const [done, setDone] = useState<{ tx: string; units: bigint } | null>(null);

  const units = toUnits(amount, decimals);
  const tooMuch = units != null && units > most;

  async function onWithdraw() {
    if (units == null) return;
    setBusy(true); setErr(null);
    try {
      const { txHash } = await withdrawEarnings(await getSigner(), info, units, (p) => setProgress(p.message));
      setDone({ tx: txHash, units });
    } catch (e) {
      setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Withdrawal failed.");
    } finally {
      setProgress(null);
      setBusy(false);
      qc.invalidateQueries({ queryKey: ["onchain-balances"] });
      qc.invalidateQueries({ queryKey: ["wallet-usdc"] });
    }
  }

  return (
    <div onClick={() => !busy && onClose()} style={overlay}>
      <div onClick={(e) => e.stopPropagation()} style={modalCard}>
        <ModalHeader title="Withdraw earnings" onClose={onClose} busy={busy} />
        {done ? (
          <div style={modalBody}>
            <p style={{ margin: 0, color: "var(--success)", fontWeight: "var(--fw-medium)" }}>✓ {money(done.units)} is in your wallet.</p>
            {info.explorerUrl && <a href={`${info.explorerUrl}/tx/${done.tx}`} target="_blank" rel="noreferrer" style={{ color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>View transaction ↗</a>}
            <button className="btn-ghost" style={bigBtn} onClick={onClose}>Done</button>
          </div>
        ) : (
          <div style={modalBody}>
            <label style={fieldLabel}>
              How much?
              <span style={{ position: "relative" }}>
                <input inputMode="decimal" autoFocus value={amount} disabled={busy}
                  onChange={(e) => setAmount(e.target.value.trim().replace(",", "."))} style={{ ...inputStyle, paddingRight: 80 }} />
                <span style={inputSuffix}>{symbol}</span>
              </span>
              {tooMuch && <span style={{ color: "var(--warning)", fontSize: "var(--text-xs)", fontWeight: "var(--fw-regular)" }}>You can withdraw at most {money(most)} now.</span>}
            </label>

            <div style={infoCard}>
              <StatRow label="Ready to withdraw" value={money(earnings.available)} />
              {limited && <StatRow label="Left of today's limit" value={money(earnings.leftToday)} />}
            </div>

            <button className="btn-primary" style={bigBtn} disabled={busy || units == null || tooMuch} onClick={onWithdraw}>
              {busy ? "Working…" : units != null ? `Withdraw ${money(units)}` : "Withdraw"}
            </button>

            {progress && <p role="status" style={{ margin: 0, color: "var(--text-accent)", fontSize: "var(--text-sm)", textAlign: "center" }}>{progress}</p>}
            {err && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)", textAlign: "center" }}>{err}</p>}

            <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
              It goes to the wallet you are signed in with. The network fee is paid from that wallet.
              {limited ? " All suppliers share one daily limit; take the rest tomorrow." : ""}
            </p>
          </div>
        )}
      </div>
    </div>
  );
}
