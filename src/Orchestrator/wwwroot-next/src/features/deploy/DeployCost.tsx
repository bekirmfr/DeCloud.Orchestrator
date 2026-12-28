import { credits, runwayDays, type BalanceResponse } from "../billing/useBalance";
import type { PriceCalculation } from "./useDeploy";

// What a deployment costs, shown the same way on every deploy page.

/** Shown when the balance doesn't cover the deployment. */
function BuyCreditsFirst({ balance, needed, fee, onBuy }: {
  balance: BalanceResponse; needed: number; fee: number; onBuy: () => void;
}) {
  const hours = balance.minimumHours;
  const time = hours < 2 ? `${Math.round(hours * 60)} minutes` : `${hours} hours`; // minutes only on the test stack
  // Rounded so that the two numbers never look the same.
  const need = (Math.ceil(needed * 100) / 100).toFixed(2);
  const have = (Math.floor(balance.balance * 100) / 100).toFixed(2);
  return (
    <div role="status" style={{ marginTop: "var(--space-3)" }}>
      <p style={{ fontSize: "var(--text-sm)" }}>
        You need {credits(need)} to run this for {time}
        {balance.hourlyBurnRate > 0 && " together with your other VMs"}
        {fee > 0 && ", including the one-time fee"}. You have {have}.
      </p>
      <button type="button" className="btn-primary" onClick={onBuy} style={{ marginTop: "var(--space-3)" }}>
        Buy credits
      </button>
    </div>
  );
}

function Line({ label, value }: { label: string; value: string }) {
  return (
    <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline", gap: 16 }}>
      <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>{label}</span>
      <span style={{ fontFamily: "var(--font-mono)", fontWeight: "var(--fw-medium)" }}>{value}</span>
    </div>
  );
}

const formatDays = (days: number) =>
  days < 1 ? "less than a day" : days < 2 ? "one day" : `${Math.floor(days)} days`;

const note = { fontSize: "var(--text-xs)", marginTop: 4 };

/** Hourly price, one-time fee, and how long the credits last after that fee, or how many are missing. */
export function DeployCost({ price, fee = 0, balance, needed, onBuy }: {
  price?: PriceCalculation; fee?: number; balance?: BalanceResponse; needed?: number; onBuy: () => void;
}) {
  const others = balance?.hourlyBurnRate ?? 0;
  const days = price ? runwayDays(balance && balance.balance - fee, price.hourlyTotal + others) : null;
  return (
    <>
      {(price || fee > 0) && (
        <div style={{ marginTop: "var(--space-3)", paddingTop: "var(--space-3)", borderTop: "1px solid var(--border-subtle)" }}>
          {price && (
            <>
              <Line label="Estimated cost" value={`${credits(price.hourlyTotal.toFixed(4))}/hr`} />
              <p style={{ ...note, color: "var(--text-secondary)", fontFamily: "var(--font-mono)" }}>
                ≈ {price.dailyTotal.toFixed(2)}/day · {price.monthlyTotal.toFixed(2)}/month
              </p>
              {/* The estimator prices at PLATFORM DEFAULT rates (nodePricing: null).
                  A node whose operator set higher rates bills more — never below floor. */}
              <p style={{ ...note, color: "var(--text-tertiary)" }}>
                At platform default rates. The node you land on may charge more.
              </p>
            </>
          )}
          {fee > 0 && (
            <div style={{ marginTop: price ? "var(--space-3)" : 0 }}>
              <Line label="One-time template fee" value={credits(fee)} />
              <p style={{ ...note, color: "var(--text-tertiary)" }}>Charged once, when the VM first starts.</p>
            </div>
          )}
        </div>
      )}

      {balance && needed != null && balance.balance < needed ? (
        <BuyCreditsFirst balance={balance} needed={needed} fee={fee} onBuy={onBuy} />
      ) : (
        <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", marginTop: 8 }}>
          {days != null
            ? `Runs about ${formatDays(days)} on your credits${others > 0 ? " together with your other VMs" : ""}${fee > 0 ? " after the fee" : ""}.`
            : "Estimating cost…"}
        </p>
      )}
    </>
  );
}
