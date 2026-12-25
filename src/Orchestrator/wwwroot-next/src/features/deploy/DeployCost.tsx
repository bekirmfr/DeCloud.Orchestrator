import { credits } from "../billing/useBalance";
import type { PriceCalculation } from "./useDeploy";

// What a deployment costs, shown the same way on every deploy page.

/** Shown instead of the form when the balance doesn't cover the deployment. */
export function BuyCreditsFirst({ balance, costPerHour, fee = 0, onBuy }: {
  balance?: number; costPerHour?: number; fee?: number; onBuy: () => void;
}) {
  const cost = costPerHour ? `about ${credits(costPerHour.toFixed(4))} per hour` : "";
  return (
    <>
      <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
        You have {credits(balance?.toFixed(2) ?? "0.00")}.{" "}
        {fee > 0
          ? `Deploying this template costs a one-time fee of ${credits(fee)}${cost ? `, and running it ${cost}` : ""}.`
          : `Running this costs ${cost}.`}
      </p>
      <button type="button" className="btn-primary" onClick={onBuy} style={{ marginTop: "var(--space-3)" }}>
        Buy credits
      </button>
    </>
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

const note = { fontSize: "var(--text-xs)", marginTop: 4 };

/** Hourly price, one-time fee, and how long the credits last after that fee. */
export function DeployCost({ price, fee = 0, days }: { price?: PriceCalculation; fee?: number; days: number | null }) {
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

      <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", marginTop: 8 }}>
        {days != null
          ? `Runs about ${days < 1 ? "less than a day" : `${Math.floor(days)} days`} on your credits${fee > 0 ? " after the fee" : ""}.`
          : "Estimating cost…"}
      </p>
    </>
  );
}
