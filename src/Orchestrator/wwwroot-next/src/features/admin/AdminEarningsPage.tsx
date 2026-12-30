import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import { Details, type DetailRow } from "../billing/Details";
import { Choice, ClosedList, Columns, PERIODS, periodLabel } from "../billing/StatisticsSection";
import { useBalance } from "../billing/useBalance";
import { PARTS, byPeriod, bySource, formatUsdc, platformText, useStatistics, type Period } from "../billing/useStatistics";

// What the platform kept of all charges. The fees stay in the company wallet
// together with money that is not the platform's, so the details keep them apart.

/** The server's last checks (LedgerCheck, BooksCheck); null until the first one after a start. */
interface LedgerCheck { checkedAt: string; owed: number; companyBalance: number }
interface BooksCheck { platformFee: number; creditsOutstanding: number; earnedAdded?: number; earnedOutstanding?: number }

export function AdminEarningsPage() {
  const { api } = useAuth();
  const [period, setPeriod] = useState<Period>("Day");
  const { data, isLoading, isError } = useStatistics(api, "platform-earnings", period);
  const symbol = useBalance(api).data?.tokenSymbol ?? "USDC";

  const range = PERIODS.find(([p]) => p === period)![2];
  const sources = data ? bySource(data.rows) : [];
  const shown = PARTS.filter((p) => sources.some((s) => s.parts[p.key] !== 0));

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 900 }}>
      <div>
        <h1 style={{ margin: 0 }}>Platform earnings</h1>
        <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>
          The fee the platform keeps from every charge.
        </p>
      </div>

      <section className="stats">
        <Choice label="Period" value={period} onChange={setPeriod}
          options={PERIODS.map(([p, text]) => [p, text] as const)} />

        {isLoading && <p className="stats-note">Loading…</p>}
        {isError && <p role="alert" className="stats-error">Couldn't load the earnings.</p>}
        {data && (
          <div>
            <div className="stats-total">{formatUsdc(sources.reduce((a, s) => a + s.total, 0))} <span>{symbol}</span></div>
            <div className="stats-note">Earned in the {range}</div>
          </div>
        )}
        {data && sources.length > 0 && (
          <>
            <Columns columns={byPeriod(data.rows, data.starts, (d) => periodLabel(d, period))} parts={shown} symbol={symbol} />
            <ClosedList title="Fees by node and template" query={{ data: sources, isLoading, isError }}
              empty="" about={`The ${range}, in ${symbol}. A copy or download has a line for each ${period.toLowerCase()}.`}
              file={`decloud-platform-earnings-${period.toLowerCase()}.csv`}
              text={(_, separator) => platformText(data.rows, symbol, separator)}>
              {(rows) => (
                <>
                  <thead>
                    <tr>
                      <th scope="col">Source</th>
                      <th scope="col">Total</th>
                      {shown.map((p) => <th scope="col" key={p.key}>{p.label}</th>)}
                    </tr>
                  </thead>
                  <tbody>
                    {rows.map((r) => (
                      <tr key={r.key}>
                        <th scope="row">{r.name}</th>
                        <td><strong>{formatUsdc(r.total)}</strong></td>
                        {shown.map((p) => <td key={p.key}>{r.parts[p.key] === 0 ? "–" : formatUsdc(r.parts[p.key])}</td>)}
                      </tr>
                    ))}
                  </tbody>
                </>
              )}
            </ClosedList>
          </>
        )}
        <CompanyWallet symbol={symbol} />
      </section>
    </div>
  );
}

/** Whose money is in the company wallet, as of the server's last check. */
function CompanyWallet({ symbol }: { symbol: string }) {
  const { api } = useAuth();
  const { data, isError } = useQuery({
    queryKey: ["statistics", "company-wallet"],
    queryFn: async () => {
      const [wallet, books] = await Promise.all([
        api<LedgerCheck | null>("/api/payment/ledger-check"),
        api<BooksCheck | null>("/api/payment/books-check"),
      ]);
      return { wallet, books };
    },
    staleTime: 60_000,
  });
  if (isError) return <p role="alert" className="stats-error">Couldn't load the company wallet.</p>;
  if (!data) return null;

  const { wallet, books } = data;
  if (!wallet || !books) {
    return <p className="stats-note">The company wallet is shown after the server's first check, a few minutes after it starts.</p>;
  }
  const { earnedAdded = 0, earnedOutstanding = 0 } = books;
  const bought = books.creditsOutstanding - earnedOutstanding;
  const amount = (n: number) => `${n.toFixed(2)} ${symbol}`;
  const rows: DetailRow[] = [
    { label: "In the wallet", value: amount(wallet.companyBalance) },
    { label: "Owed to suppliers", value: amount(wallet.owed) },
    { label: "Bought credits not used yet", value: amount(bought) },
    { label: "Left after both", value: amount(wallet.companyBalance - wallet.owed - bought) },
    { label: "Platform fees since the start", value: amount(books.platformFee) },
    // No USDC came in for these, and they only pay DeCloud's own nodes: none goes out either.
    ...(earnedAdded > 0 ? [
      { label: "Earned credits used, no income", value: (earnedAdded - earnedOutstanding).toFixed(2) },
      { label: "Earned credits not used yet", value: earnedOutstanding.toFixed(2) },
    ] : []),
    { label: "Checked", value: new Date(wallet.checkedAt).toLocaleString() },
  ];
  return <Details summary="Company wallet" rows={rows} />;
}
