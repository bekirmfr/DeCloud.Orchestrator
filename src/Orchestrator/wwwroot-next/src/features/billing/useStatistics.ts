import { useQuery } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// Spending and earnings per day, week or month, added up by the server from the
// billing ledger. GET /api/payment/{spending,earnings,platform-earnings}?period&from&timeZone.
// This module turns those rows into chart columns and table rows; pure functions,
// unit-tested in __tests__/statistics.test.ts.

export type Period = "Day" | "Week" | "Month";
export type StatsKind = "spending" | "earnings" | "platform-earnings";

interface CostSplit {
  cpu: number; memory: number; storage: number; bandwidth: number; gpu: number; replication: number;
}
export interface SpendingRow {
  start: string; vmId: string; vmName?: string | null;
  total: number; resources: CostSplit; templateFees: number; snapshots: number; unspecified: number;
}
export interface EarningsRow {
  start: string; source: "Node" | "Template"; sourceId: string; sourceName?: string | null;
  total: number; settled: number; resources: CostSplit; relay: number; unspecified: number;
}

// What money was for. The order is the stacking order and fixes each part's
// colour (--series-N), so a colour never changes meaning when a part is absent.
export const PARTS = [
  { key: "cpu", label: "CPU", color: "var(--series-1)" },
  { key: "memory", label: "Memory", color: "var(--series-2)" },
  { key: "storage", label: "Disk", color: "var(--series-3)" },
  { key: "bandwidth", label: "Bandwidth", color: "var(--series-4)" },
  { key: "gpu", label: "GPU", color: "var(--series-5)" },
  { key: "replication", label: "Replication", color: "var(--series-6)" },
  { key: "snapshots", label: "Snapshots", color: "var(--series-9)" },
  { key: "templateFees", label: "Template fees", color: "var(--series-7)" },
  { key: "relay", label: "Relay", color: "var(--series-8)" },
  { key: "unspecified", label: "Not recorded", color: "var(--series-none)" },
] as const;
export type PartKey = (typeof PARTS)[number]["key"];
export type Parts = Record<PartKey, number>;

/** One server row, whichever endpoint it came from. */
export interface StatRow { start: number; id: string; name: string; total: number; settled?: number; parts: Parts }

const shortId = (id: string) => (id.length > 12 ? `${id.slice(0, 8)}…` : id);

export const fromSpending = (r: SpendingRow): StatRow => ({
  start: Date.parse(r.start), id: r.vmId, name: r.vmName || shortId(r.vmId), total: r.total,
  parts: { ...r.resources, snapshots: r.snapshots, templateFees: r.templateFees, relay: 0, unspecified: r.unspecified },
});

export const fromEarnings = (r: EarningsRow): StatRow => {
  const template = r.source === "Template";
  return {
    start: Date.parse(r.start), id: `${r.source}:${r.sourceId}`,
    name: r.sourceName || (r.sourceId ? shortId(r.sourceId) : "Unknown template"),
    total: r.total, settled: r.settled,
    parts: { ...r.resources, snapshots: 0, templateFees: template ? r.total : 0, relay: r.relay, unspecified: template ? 0 : r.unspecified },
  };
};

/**
 * Starts of the last 30 days, 12 weeks (from Monday) or 12 months, oldest first,
 * at midnight in the browser's time zone. The server groups in the same zone, so
 * these match the rows' `start`.
 */
export function periodStarts(period: Period, now = new Date()): Date[] {
  const [y, m, d] = [now.getFullYear(), now.getMonth(), now.getDate()];
  if (period === "Month") return Array.from({ length: 12 }, (_, i) => new Date(y, m - 11 + i, 1));
  if (period === "Week") {
    const monday = d - ((now.getDay() + 6) % 7);
    return Array.from({ length: 12 }, (_, i) => new Date(y, m, monday - 7 * (11 - i)));
  }
  return Array.from({ length: 30 }, (_, i) => new Date(y, m, d - 29 + i));
}

export interface Total { key: string; name: string; total: number; settled: number; parts: Parts }

const empty = (key: string, name: string): Total => ({
  key, name, total: 0, settled: 0,
  parts: Object.fromEntries(PARTS.map((p) => [p.key, 0])) as Parts,
});

function addTo(sum: Total, row: StatRow) {
  sum.total += row.total;
  sum.settled += row.settled ?? 0;
  for (const p of PARTS) sum.parts[p.key] += row.parts[p.key];
}

/** One total per period, empty periods included, oldest first. */
export function byPeriod(rows: StatRow[], starts: Date[], label: (d: Date) => string): Total[] {
  const totals = starts.map((s) => empty(String(s.getTime()), label(s)));
  const index = new Map(totals.map((t) => [t.key, t]));
  for (const row of rows) {
    const t = index.get(String(row.start));
    if (t) addTo(t, row);
  }
  return totals;
}

/** One total per VM, node or template, largest first. */
export function bySource(rows: StatRow[]): Total[] {
  const index = new Map<string, Total>();
  for (const row of rows) {
    let t = index.get(row.id);
    if (!t) index.set(row.id, (t = empty(row.id, row.name)));
    addTo(t, row);
  }
  return [...index.values()].sort((a, b) => b.total - a.total);
}

/** Round axis values from 0 up to at least `max`: 3 to 5 steps of 1, 2 or 5 × 10ⁿ. */
export function axisTicks(max: number): number[] {
  if (!(max > 0)) return [0, 1];
  const rough = max / 4;
  const magnitude = 10 ** Math.floor(Math.log10(rough));
  const step = [1, 2, 5, 10].map((f) => f * magnitude).find((s) => s >= rough)!;
  return Array.from({ length: Math.ceil(max / step - 1e-9) + 1 }, (_, i) => i * step);
}

/** Two decimals, more for sums under a cent so that a small charge never reads 0.00. */
export function formatUsdc(n: number): string {
  if (n === 0) return "0.00";
  if (Math.abs(n) < 0.000001) return "<0.000001";
  return Math.abs(n) >= 0.01 ? n.toFixed(2) : String(Number(n.toFixed(6)));
}

/** One on-chain transaction that added earnings, after the platform fee. */
export interface TransactionRow {
  txHash: string; sentAt?: string | null; lastChargeAt: string;
  total: number; platformFee: number; resources: CostSplit; templateFees: number; relay: number; unspecified: number;
}
export interface Transaction { txHash: string; sentAt?: string | null; lastChargeAt: string; total: number; platformFee: number; parts: Parts }

export const fromTransaction = ({ resources, templateFees, relay, unspecified, ...t }: TransactionRow): Transaction =>
  ({ ...t, parts: { ...resources, snapshots: 0, templateFees, relay, unspecified } });

/** Credits added to the account. No transaction: the balance carried over from the old contract. */
/** kind 1: carried over, 2: bought, 3: earned, with what for in `text`. */
export interface Purchase { at: string; credits: number; txHash?: string | null; kind?: number | string; text?: string | null }

export const isEarned = (p: Purchase) => p.kind === 3 || p.kind === "Earned";
/** Where credits came from, if not from a payment on the chain. */
export const originOf = (p: Purchase) =>
  isEarned(p) ? `Earned credits${p.text ? `: ${p.text}` : ""}` : "Carried over from the old contract";

// Lists as text: tabs to paste into a sheet or commas for a CSV file. Plain digits, never 1e-7.
// What a node earns with snapshots counts as replication, here and in the payout contract.
const EARNED = PARTS.filter((p) => p.key !== "snapshots");
const digits = (n: number) => n.toFixed(9).replace(/\.?0+$/, "");
const asText = (lines: string[][], separator: "\t" | ",") => lines.map((line) => line.join(separator)).join("\r\n");

/** Text that somebody chose: quoted, and never the start of a formula in a sheet. */
const name = (text: string) => `"${text.replace(/^[=+\-@\t\r]/, "'$&").replace(/"/g, '""')}"`;

/** The transactions with every column and digit. */
export function transactionsText(rows: Transaction[], symbol: string, separator: "\t" | ","): string {
  return asText([
    ["Sent (UTC)", "Transaction", `Earned (${symbol})`, ...EARNED.map((p) => p.label), "Platform fee (not in earned)"],
    ...rows.map((t) => [t.sentAt ?? `after ${t.lastChargeAt}`, t.txHash, digits(t.total),
      ...EARNED.map((p) => digits(t.parts[p.key])), digits(t.platformFee)]),
  ], separator);
}

export function purchasesText(rows: Purchase[], separator: "\t" | ","): string {
  return asText([
    ["Added (UTC)", "Credits", "From"],
    ...rows.map((p) => [p.at, digits(p.credits), p.txHash ?? (p.text ? name(originOf(p)) : originOf(p))]),
  ], separator);
}

/** The platform's fees with every digit: a line for each source in each period. */
export function platformText(rows: StatRow[], symbol: string, separator: "\t" | ","): string {
  return asText([
    ["From (UTC)", "Source", `Fee (${symbol})`, ...EARNED.map((p) => p.label)],
    ...rows.map((r) => [new Date(r.start).toISOString(), name(r.name), digits(r.total),
      ...EARNED.map((p) => digits(r.parts[p.key]))]),
  ], separator);
}

export function useTransactions(api: Api, period: Period, enabled: boolean) {
  return useQuery({
    queryKey: ["statistics", "transactions", period],
    queryFn: async () => {
      const from = periodStarts(period)[0]!.toISOString();
      return (await api<TransactionRow[]>(`/api/payment/earnings/transactions?from=${from}`)).map(fromTransaction);
    },
    enabled,
    staleTime: 60_000,
  });
}

export function usePurchases(api: Api, enabled: boolean) {
  return useQuery({
    // Under "balance", so that a new purchase refreshes it.
    queryKey: ["balance", "purchases"],
    queryFn: () => api<Purchase[]>("/api/payment/purchases"),
    enabled,
    staleTime: 60_000,
  });
}

export function useStatistics(api: Api, kind: StatsKind, period: Period) {
  return useQuery({
    queryKey: ["statistics", kind, period],
    queryFn: async (): Promise<{ rows: StatRow[]; starts: Date[] }> => {
      const starts = periodStarts(period);
      const qs = new URLSearchParams({
        period,
        from: starts[0]!.toISOString(),
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
      });
      const rows = kind === "spending"
        ? (await api<SpendingRow[]>(`/api/payment/spending?${qs}`)).map(fromSpending)
        : (await api<EarningsRow[]>(`/api/payment/${kind}?${qs}`)).map(fromEarnings);
      return { rows, starts };
    },
    staleTime: 60_000,
  });
}
