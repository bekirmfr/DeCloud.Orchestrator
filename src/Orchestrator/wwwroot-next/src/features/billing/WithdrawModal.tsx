import { useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import { useDepositInfo } from "./useBalance";
import { withdrawDeposit } from "./paymentClient";
import { ModalHeader, StatRow, overlay, modalCard, modalBody, infoCard, inputStyle, bigBtn } from "./DepositModal";

const rejected = (e: unknown) => {
  const c = (e as { code?: unknown })?.code;
  return c === "ACTION_REJECTED" || c === 4001;
};

// Take unused deposit back to the wallet.
export function WithdrawModal({ max, unpaid, running, sym, onClose }: {
  max: number; unpaid: number; running: boolean; sym: string; onClose: () => void;
}) {
  const { api, getSigner } = useAuth();
  const qc = useQueryClient();
  const { data: info } = useDepositInfo(api);

  const [amount, setAmount] = useState("");
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const [doneTx, setDoneTx] = useState<string | null>(null);

  const n = Number(amount);
  const valid = amount.trim() !== "" && n > 0 && n <= max;

  async function onWithdraw() {
    if (!info || !valid) return;
    setBusy(true); setErr(null); setProgress(null);
    try {
      const { txHash } = await withdrawDeposit(await getSigner(), info, amount.trim(), (p) => setProgress(p.message));
      setDoneTx(txHash);
      qc.invalidateQueries({ queryKey: ["balance"] });
      qc.invalidateQueries({ queryKey: ["onchain-balances"] });
      qc.invalidateQueries({ queryKey: ["wallet-usdc"] });
    } catch (e) {
      setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Withdrawal failed.");
    } finally {
      setBusy(false); setProgress(null);
    }
  }

  return (
    <div onClick={() => !busy && onClose()} style={overlay}>
      <div role="dialog" aria-modal="true" aria-label={`Withdraw ${sym}`} onClick={(e) => e.stopPropagation()} style={modalCard}>
        <ModalHeader icon="↩" title={`Withdraw ${sym}`} onClose={onClose} busy={busy} />
        <div style={modalBody}>
          {doneTx ? (
            <>
              <p style={{ margin: 0, color: "var(--success)", fontWeight: "var(--fw-medium)" }}>✓ Sent to your wallet</p>
              {info?.explorerUrl && <a href={`${info.explorerUrl}/tx/${doneTx}`} target="_blank" rel="noreferrer" style={{ color: "var(--accent)", fontSize: "var(--text-sm)" }}>View transaction ↗</a>}
              <button className="btn-ghost" style={bigBtn} onClick={onClose}>Done</button>
            </>
          ) : (
            <>
              <div style={infoCard}>
                <StatRow label="You can withdraw" value={`${max} ${sym}`} />
                {unpaid > 0 && <StatRow label="Kept for usage not billed yet" value={`${unpaid.toFixed(4)} ${sym}`} />}
              </div>
              <label style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)", fontSize: "var(--text-sm)" }}>
                Amount ({sym})
                <input type="number" min={0} max={max} step="any" placeholder="10.00" value={amount} disabled={busy}
                  onChange={(e) => setAmount(e.target.value)} style={inputStyle} />
              </label>
              <button className="btn-ghost" style={{ alignSelf: "start", fontSize: "var(--text-sm)" }} disabled={busy} onClick={() => setAmount(String(max))}>Use the full amount</button>
              {n > max && <p style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)" }}>That is more than you can withdraw.</p>}
              {running && (
                <p style={{ margin: 0, color: "var(--warning)", fontSize: "var(--text-sm)" }}>
                  You have running VMs. If your balance reaches zero, they are stopped after 24 hours.
                </p>
              )}
              <button className="btn-primary" style={bigBtn} disabled={busy || !info || !valid} onClick={onWithdraw}>
                {busy ? "Working…" : `Withdraw ${sym}`}
              </button>
            </>
          )}
          {progress && <p role="status" style={{ margin: 0, color: "var(--text-accent)", fontSize: "var(--text-sm)", textAlign: "center" }}>{progress}</p>}
          {err && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)", textAlign: "center" }}>{err}</p>}
        </div>
      </div>
    </div>
  );
}
