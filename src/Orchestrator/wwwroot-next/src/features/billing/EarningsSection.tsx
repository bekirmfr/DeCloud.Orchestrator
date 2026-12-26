import { useState } from "react";
import type { CSSProperties } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import type { DepositInfoResponse } from "./useBalance";
import { WrongNetwork, withdrawFromOldContract, withdrawable } from "./paymentClient";
import { unitsText, useEarnings } from "./useEarnings";
import { useStatistics } from "./useStatistics";
import { rejected } from "./DepositModal";
import { Details, type DetailRow } from "./Details";
import { WithdrawModal } from "./WithdrawModal";

// Wallet page: what a supplier can withdraw, what still waits, and what is not
// in the contract yet. How it works, and the contract itself, are in the details.

const card: CSSProperties = {
  padding: "var(--space-4)", border: "1px solid var(--border)", borderRadius: "var(--radius)",
  background: "var(--surface-1)", display: "flex", flexDirection: "column", gap: "var(--space-3)",
};
const line: CSSProperties = { display: "flex", justifyContent: "space-between", alignItems: "center", gap: "var(--space-3)", flexWrap: "wrap" };
const small: CSSProperties = { color: "var(--text-tertiary)", fontSize: "var(--text-xs)" };
const when = (d: Date) => d.toLocaleString(undefined, { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });

function Amount({ label, value, hint, quiet }: { label: string; value: string; hint?: string; quiet?: boolean }) {
  return (
    <div>
      <span style={small}>{label}</span>
      <div style={{ fontSize: "var(--text-md)", color: quiet ? "var(--text-secondary)" : undefined }}>{value}</div>
      {hint && <span style={small}>{hint}</span>}
    </div>
  );
}

export function EarningsSection({ info, symbol }: { info: DepositInfoResponse; symbol: string }) {
  const { api, getSigner } = useAuth();
  const qc = useQueryClient();
  const { data: earnings, isLoading, error } = useEarnings(info);
  // What our books owe this wallet beyond what is in a contract, from nodes and templates alike.
  const { data: year } = useStatistics(api, "earnings", "Month");
  const notAdded = Math.max(0, (year?.rows ?? []).reduce((sum, r) => sum + r.total - (r.settled ?? 0), 0));

  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);

  const payouts = earnings?.payouts;
  const money = (units: bigint) => `${unitsText(units, earnings!.decimals)} ${symbol}`;
  const limited = !!payouts && payouts.available > payouts.leftToday;

  async function onWithdrawOld() {
    setBusy(true); setErr(null);
    try {
      await withdrawFromOldContract(await getSigner(), info, (p) => setProgress(p.message));
      qc.invalidateQueries({ queryKey: ["onchain-balances"] });
    } catch (e) {
      setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Withdrawal failed.");
    } finally {
      setProgress(null);
      setBusy(false);
    }
  }

  const rows: DetailRow[] = payouts ? [
    { label: "Added so far", value: money(payouts.earned) },
    { label: "Withdrawn so far", value: money(payouts.withdrawn) },
    { label: "Daily limit, all suppliers together", value: money(payouts.dailyLimit) },
    { label: "Left of it today (UTC)", value: money(payouts.leftToday) },
    {
      label: "Contract", value: info.payoutContractAddress,
      href: info.explorerUrl ? `${info.explorerUrl}/address/${info.payoutContractAddress}` : undefined,
    },
  ] : [];

  return (
    <section style={card}>
      <strong style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>Earnings</strong>

      {isLoading && <p style={{ margin: 0, ...small }}>Loading…</p>}
      {error && !earnings && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)" }}>{error instanceof WrongNetwork ? error.message : "Couldn't read your earnings from the network."}</p>}

      <div style={line}>
        <div style={{ display: "flex", gap: "var(--space-5)", flexWrap: "wrap" }}>
          {payouts && <Amount label="Ready to withdraw" value={money(payouts.available)} hint={limited ? `${money(payouts.leftToday)} of it today` : undefined} />}
          {payouts?.freeAt && <Amount quiet label="Waiting" value={money(payouts.waiting)} hint={`ready ${when(payouts.freeAt)}`} />}
          <Amount quiet label="Not added yet" value={`${notAdded.toFixed(2)} ${symbol}`} />
        </div>
        {payouts && (
          <button className="btn-ghost" disabled={busy || withdrawable(payouts) === 0n} onClick={() => { setErr(null); setOpen(true); }}>Withdraw earnings</button>
        )}
      </div>

      {!!earnings?.inOldContract && (
        <div style={{ ...line, paddingTop: "var(--space-3)", borderTop: "1px solid var(--border-subtle)" }}>
          <Amount label="Earned earlier, in the old contract" value={money(earnings.inOldContract)} />
          <button className="btn-ghost" disabled={busy} onClick={onWithdrawOld}>{payouts ? "Withdraw these too" : "Withdraw earnings"}</button>
        </div>
      )}

      {progress && <p role="status" style={{ margin: 0, color: "var(--text-accent)", fontSize: "var(--text-sm)" }}>{progress}</p>}
      {err && <p role="alert" style={{ margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)" }}>{err}</p>}

      {payouts && (
        <Details summary="Earnings details" rows={rows}>
          <p style={{ margin: "0 0 var(--space-2)", lineHeight: 1.5 }}>
            Once at least 1 {symbol} is owed to you, it is added to the payout contract, at most once a day.
            There it waits 24 hours, so that a mistake can still be stopped. After that it is yours: withdraw all of it or a part, whenever you like.
          </p>
        </Details>
      )}

      {open && payouts && <WithdrawModal info={info} earnings={payouts} decimals={earnings.decimals} symbol={symbol} onClose={() => setOpen(false)} />}
    </section>
  );
}
