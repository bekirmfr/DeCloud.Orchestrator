import { useState } from "react";
import type { CSSProperties } from "react";
import { useAuth } from "../../auth/AuthProvider";
import type { DepositInfoResponse } from "./useBalance";
import { WrongNetwork, withdrawable } from "./paymentClient";
import { unitsText, useEarnings } from "./useEarnings";
import { useStatistics } from "./useStatistics";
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
  const { api } = useAuth();
  const { data: earnings, isLoading, error } = useEarnings(info);
  // What our books owe this wallet beyond what is in the contract, from nodes and templates alike.
  const { data: year } = useStatistics(api, "earnings", "Month");
  const notAdded = Math.max(0, (year?.rows ?? []).reduce((sum, r) => sum + r.total - (r.settled ?? 0), 0));

  const [open, setOpen] = useState(false);

  const money = (units: bigint) => `${unitsText(units, earnings!.decimals)} ${symbol}`;
  const limited = !!earnings && earnings.available > earnings.leftToday;

  const rows: DetailRow[] = earnings ? [
    { label: "Added so far", value: money(earnings.earned) },
    { label: "Withdrawn so far", value: money(earnings.withdrawn) },
    { label: "Daily limit, all suppliers together", value: money(earnings.dailyLimit) },
    { label: "Left of it today (UTC)", value: money(earnings.leftToday) },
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
          {earnings && <Amount label="Ready to withdraw" value={money(earnings.available)} hint={limited ? `${money(earnings.leftToday)} of it today` : undefined} />}
          {earnings?.freeAt && <Amount quiet label="24-hour wait" value={money(earnings.waiting)} hint={`ready ${when(earnings.freeAt)}`} />}
          <Amount quiet label="Pending earnings" value={`${notAdded.toFixed(2)} ${symbol}`} />
        </div>
        {earnings && (
          <button className="btn-ghost" disabled={withdrawable(earnings) === 0n} onClick={() => setOpen(true)}>Withdraw earnings</button>
        )}
      </div>

      {earnings && (
        <Details summary="Earnings details" rows={rows}>
          <p style={{ margin: "0 0 var(--space-2)", lineHeight: 1.5 }}>
            <strong>Pending earnings</strong> are what you have earned from recent usage and are so far only in our books.
            Once they reach 1 {symbol}, they are added to the payout contract, at most once a day.{" "}
            In the <strong>24-hour wait</strong> they are in the contract, but not free yet, so that a mistake can still be stopped.{" "}
            <strong>Ready to withdraw</strong> is yours: take all of it or a part, whenever you like.
          </p>
        </Details>
      )}

      {open && earnings && <WithdrawModal info={info} earnings={earnings} symbol={symbol} onClose={() => setOpen(false)} />}
    </section>
  );
}
