import { useQuery } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// Money state. Lives here rather than in `deploy` because both the deploy fund
// gate and the dashboard runway panel need it — a billing concern, not a
// deploy one. GET /api/payment/balance → ApiResponse<BalanceResponse>.

export interface PendingDeposit {
  txHash: string;
  amount: number;
  confirmations: number;
  requiredConfirmations: number;
  createdAt: string;
}

export interface UsageSummary {
  vmId: string;
  cost: number;
  duration: string;
  createdAt: string;
}

export interface BalanceResponse {
  /** Credits that can be spent now: bought minus used. */
  balance: number;
  /** The part of `balance` that was earned: it only pays for VMs on DeCloud's own nodes. */
  ownNodesOnly?: number;
  confirmedBalance: number;
  pendingDeposits: number;
  unpaidUsage: number;
  totalBalance: number;
  /** Sum of HourlyRateCrypto across Running, non-paused VMs (server-computed). */
  hourlyBurnRate: number;
  /** How many hours the credit must last, for all VMs together, to deploy another one. */
  minimumHours: number;
  /** What earnings are paid out in, and what credits are bought with. */
  tokenSymbol: string;
  pendingDepositsList?: PendingDeposit[];
  recentUsage?: UsageSummary[];
}

/**
 * How a customer's amounts are written: "18.13 credits". One credit costs 1 USD
 * and is bought with 1 USDC, so the numbers are the server's own. Earnings are
 * paid out in USDC and are never written this way.
 */
export const credits = (amount: number | string) => `${amount} ${Number(amount) === 1 ? "credit" : "credits"}`;

export const HOURS_PER_MONTH = 24 * 30; // as the server's price calculation

/** What something costs: billed by the hour, but one more GB of disk only shows in the price of a month. */
export const rate = (perHour: number, upTo = perHour) => {
  const show = (hours: number, digits: number) =>
    [...new Set([perHour, upTo].map((price) => (price * hours).toFixed(digits)))].join(" to ");
  // In a narrow place the hour goes to a line of its own.
  return [`≈ ${show(HOURS_PER_MONTH, 2)} credits/month`, `(≈ ${show(1, 4)}/h)`].map((s) => s.replace(/ (?!to )/g, "\u00a0")).join(" ");
};

export function useBalance(api: Api) {
  return useQuery({
    queryKey: ["balance"],
    queryFn: () => api<BalanceResponse>("/api/payment/balance"),
    staleTime: 20_000,
    // POLLED, not pushed: the hub has no BalanceUpdated emit yet (DESIGN §6.9
    // defers it). This is the one number on the dashboard that isn't real-time.
    refetchInterval: 30_000,
  });
}

/**
 * Days of runway: balance ÷ hourly burn. Null when nothing is burning (runway
 * is unbounded, not zero) or the balance is unknown. Pure — unit-tested.
 */
export function runwayDays(balance: number | undefined, hourlyRate: number | undefined): number | null {
  if (balance == null || !hourlyRate || hourlyRate <= 0) return null;
  return balance / (hourlyRate * 24);
}

/**
 * Human runway for a KNOWN number of days. The null case is deliberately NOT
 * handled here: zero burn means something different depending on whether any
 * workloads are running (nothing deployed vs. deployed but not being billed),
 * and only the caller knows which. See DashboardPage.
 */
export function formatRunway(days: number): string {
  if (days < 1) return "Less than a day";
  if (days < 2) return "One day";
  if (days > 365) return "Over a year";
  return `${Math.floor(days)} days`;
}

/** Below this, the runway panel warns. Roughly "top up this week". */
export const LOW_RUNWAY_DAYS = 3;

// ── Deposit config ────────────────────────────────────────────────────────
// GET /api/payment/deposit-info → the on-chain deposit target + chain metadata
// (company wallet, payout contract, USDC token, chain, explorer, minimum, confirmation depth).
// Config, so it's cached hard. The Wallet page shows it; the native deposit flow
// (Slice 2) will use the addresses to build the ethers txs.
export interface DepositInfoResponse {
  /** Where suppliers withdraw their earnings. Empty while there is none. */
  payoutContractAddress: string;
  /** Where USDC is sent to buy credits. Empty when credits cannot be bought. */
  companyWalletAddress: string;
  usdcTokenAddress: string;
  chainId: string;
  chainName: string;
  explorerUrl: string;
  minDeposit: number;
  requiredConfirmations: number;
}

export function useDepositInfo(api: Api) {
  return useQuery({
    queryKey: ["deposit-info"],
    queryFn: () => api<DepositInfoResponse>("/api/payment/deposit-info"),
    staleTime: Infinity,
  });
}

// The same settings, asked for again every time the caller opens. For paying: a
// tab can stay open across a server update, and money must not go by old settings.
export function useFreshDepositInfo(api: Api) {
  const query = useQuery({
    queryKey: ["deposit-info"],
    queryFn: () => api<DepositInfoResponse>("/api/payment/deposit-info"),
    staleTime: Infinity,
    refetchOnMount: "always",
  });
  const checked = query.isFetchedAfterMount && !query.isFetching;
  return { info: query.data, fresh: checked && !query.isError, failed: checked && query.isError };
}
