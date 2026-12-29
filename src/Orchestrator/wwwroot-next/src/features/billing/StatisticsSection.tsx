import { useState } from "react";
import type { ReactNode } from "react";
import type { UseQueryResult } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import {
  PARTS, axisTicks, byPeriod, bySource, formatUsdc, purchasesText, transactionsText, usePurchases, useStatistics, useTransactions,
  type Period, type StatsKind, type Total,
} from "./useStatistics";
import "./statistics.css";

// Wallet page: spending per VM and earnings per node or template, by day, week
// or month, with what the money was for. The table carries every number the
// chart shows, so nothing depends on hover or colour.

export const PERIODS: [Period, string, string][] = [
  ["Day", "Day", "last 30 days"],
  ["Week", "Week", "last 12 weeks"],
  ["Month", "Month", "last 12 months"],
];

export const periodLabel = (d: Date, period: Period) => d.toLocaleDateString(undefined, period === "Month"
  ? { month: "short", year: "numeric" }
  : { day: "numeric", month: "short" });

export function Choice<T extends string>({ label, value, options, onChange }: {
  label: string; value: T; options: (readonly [T, string])[]; onChange: (v: T) => void;
}) {
  return (
    <div role="group" aria-label={label} className="stats-choice">
      {options.map(([v, text]) => (
        <button key={v} type="button" aria-pressed={v === value} onClick={() => onChange(v)}>{text}</button>
      ))}
    </div>
  );
}

export function StatisticsSection({ api, payoutSymbol, explorerTx }: {
  api: Api; payoutSymbol: string; explorerTx: (hash: string) => string | undefined;
}) {
  const [kind, setKind] = useState<StatsKind>("spending");
  const [period, setPeriod] = useState<Period>("Day");
  const [rowsBy, setRowsBy] = useState<"source" | "period">("source");
  const { data, isLoading, isError } = useStatistics(api, kind, period);

  // Customers spend credits; suppliers are paid in the token.
  const symbol = kind === "spending" ? "credits" : payoutSymbol;
  const range = PERIODS.find(([p]) => p === period)![2];
  const sources = data ? bySource(data.rows) : [];
  const periods = data ? byPeriod(data.rows, data.starts, (d) => periodLabel(d, period)) : [];
  const total = sources.reduce((a, s) => a + s.total, 0);
  const settled = sources.reduce((a, s) => a + s.settled, 0);
  const shown = PARTS.filter((p) => sources.some((s) => s.parts[p.key] !== 0));

  return (
    <section className="stats">
      <div className="stats-controls">
        <Choice label="What to show" value={kind} onChange={setKind}
          options={[["spending", "Spending"], ["earnings", "Earnings"]]} />
        <Choice label="Period" value={period} onChange={setPeriod}
          options={PERIODS.map(([p, text]) => [p, text] as const)} />
      </div>

      {isLoading && <p className="stats-note">Loading…</p>}
      {isError && <p role="alert" className="stats-error">Couldn't load the statistics.</p>}
      {data && sources.length === 0 && (
        <p className="stats-note">
          {kind === "spending" ? "No charges" : "No earnings"} in the {range}.
        </p>
      )}

      {data && sources.length > 0 && (
        <>
          <div>
            <div className="stats-total">{formatUsdc(total)} <span>{symbol}</span></div>
            <div className="stats-note">
              {kind === "spending"
                ? `Charged in the ${range}`
                : `Earned in the ${range} after the platform fee and any relay share, ${formatUsdc(settled)} of it settled`}
            </div>
          </div>

          <Columns columns={periods} parts={shown} symbol={symbol} />

          <Choice label="Table rows" value={rowsBy} onChange={setRowsBy} options={[
            ["source", kind === "spending" ? "By virtual machine" : "By node or template"],
            ["period", `By ${period.toLowerCase()}`],
          ]} />
          <Table
            rows={rowsBy === "source" ? sources : periods.filter((p) => p.total !== 0).reverse()}
            parts={shown}
            heading={rowsBy === "period" ? period : kind === "spending" ? "Virtual machine" : "Source"}
            showSettled={kind === "earnings"}
            symbol={symbol}
          />
        </>
      )}

      {kind === "spending"
        ? <Purchases api={api} explorerTx={explorerTx} />
        : <Transactions api={api} period={period} range={range} symbol={symbol} explorerTx={explorerTx} />}
    </section>
  );
}

type Part = (typeof PARTS)[number];

type ExplorerTx = (hash: string) => string | undefined;

function TxLink({ hash, explorerTx }: { hash: string; explorerTx: ExplorerTx }) {
  const url = explorerTx(hash);
  const short = `${hash.slice(0, 6)}…${hash.slice(-4)}`;
  return url ? <a href={url} target="_blank" rel="noreferrer">{short}</a> : <>{short}</>;
}

/** A list that is closed until somebody wants to know; with setOpen it is not even fetched before. To copy or download as a whole. */
export function ClosedList<T>({ title, query, setOpen, empty, about, file, text, children }: {
  title: string; query: Pick<UseQueryResult<T[]>, "data" | "isLoading" | "isError">; setOpen?: (open: boolean) => void;
  empty: string; about: string; file: string;
  text: (rows: T[], separator: "\t" | ",") => string;
  children: (rows: T[]) => ReactNode;
}) {
  const [copied, setCopied] = useState(false);
  const { data: rows, isLoading, isError } = query;
  const what = title.toLowerCase();

  async function copy() {
    try {
      await navigator.clipboard.writeText(text(rows!, "\t"));
      setCopied(true);
      setTimeout(() => setCopied(false), 2000);
    } catch { /* clipboard blocked: the download still works */ }
  }
  function download() {
    const url = URL.createObjectURL(new Blob([text(rows!, ",")], { type: "text/csv" }));
    const a = document.createElement("a");
    a.href = url;
    a.download = file;
    a.click();
    URL.revokeObjectURL(url);
  }

  return (
    <details className="stats-details" onToggle={(e) => setOpen?.(e.currentTarget.open)}>
      <summary>{title}</summary>
      {isLoading && <p className="stats-note">Loading…</p>}
      {isError && <p role="alert" className="stats-error">Couldn't load the {what}.</p>}
      {rows?.length === 0 && <p className="stats-note">{empty}</p>}
      {rows && rows.length > 0 && (
        <>
          <div className="stats-details-bar">
            <p className="stats-note">{about}</p>
            <span role="status" className="stats-note">{copied ? "Copied" : ""}</span>
            <button type="button" title="Copy" aria-label={`Copy the ${what}`} onClick={copy}>
              <svg viewBox="0 0 24 24" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4V5a1 1 0 0 1 1-1h10v1" /></svg>
            </button>
            <button type="button" title="Download as CSV" aria-label={`Download the ${what} as CSV`} onClick={download}>
              <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 4v11m-4-4 4 4 4-4M5 20h14" /></svg>
            </button>
          </div>
          <div className="stats-scroll"><table>{children(rows)}</table></div>
        </>
      )}
    </details>
  );
}

/** Every time credits were bought, whatever the period above: a customer's receipts. */
function Purchases({ api, explorerTx }: { api: Api; explorerTx: ExplorerTx }) {
  const [open, setOpen] = useState(false);
  const day = (iso: string) => new Date(iso).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
  return (
    <ClosedList title="Credit purchases" query={usePurchases(api, open)} setOpen={setOpen}
      empty="No purchases yet." about="All credits you bought, newest first."
      file="decloud-credit-purchases.csv" text={purchasesText}>
      {(rows) => (
        <>
          <thead><tr><th scope="col">Date</th><th scope="col">Payment</th><th scope="col">Credits</th></tr></thead>
          <tbody>
            {rows.map((p) => (
              <tr key={p.txHash ?? p.at}>
                <td>{day(p.at)}</td>
                <td>{p.txHash ? <TxLink hash={p.txHash} explorerTx={explorerTx} /> : "Carried over from the old contract"}</td>
                <td><strong>{formatUsdc(p.credits)}</strong></td>
              </tr>
            ))}
          </tbody>
        </>
      )}
    </ClosedList>
  );
}

/** The on-chain transactions that added the earnings above. */
function Transactions({ api, period, range, symbol, explorerTx }: {
  api: Api; period: Period; range: string; symbol: string; explorerTx: ExplorerTx;
}) {
  const [open, setOpen] = useState(false);
  const day = (iso: string) => new Date(iso).toLocaleDateString(undefined, { day: "numeric", month: "short" });
  return (
    <ClosedList title="On-chain transactions" query={useTransactions(api, period, open)} setOpen={setOpen}
      empty={`No transactions in the ${range}.`} about={`Added to your earnings, after the platform fee and any relay share, ${range}, in ${symbol}.`}
      file="decloud-earnings-transactions.csv" text={(rows, separator) => transactionsText(rows, symbol, separator)}>
      {(rows) => {
        const parts = PARTS.filter((p) => rows.some((t) => t.parts[p.key] !== 0));
        return (
          <>
            <thead>
              <tr>
                <th scope="col">Date</th>
                <th scope="col">Transaction</th>
                <th scope="col">Total</th>
                {parts.map((p) => <th scope="col" key={p.key}>{p.label}</th>)}
              </tr>
            </thead>
            <tbody>
              {rows.map((t) => (
                <tr key={t.txHash}>
                  <td>{t.sentAt ? day(t.sentAt) : `after ${day(t.lastChargeAt)}`}</td>
                  <td><TxLink hash={t.txHash} explorerTx={explorerTx} /></td>
                  <td><strong>{formatUsdc(t.total)}</strong></td>
                  {parts.map((p) => <td key={p.key}>{t.parts[p.key] === 0 ? "–" : formatUsdc(t.parts[p.key])}</td>)}
                </tr>
              ))}
            </tbody>
          </>
        );
      }}
    </ClosedList>
  );
}

const CHART_HEIGHT = 200;

export function Columns({ columns, parts, symbol }: { columns: Total[]; parts: Part[]; symbol: string }) {
  const [active, setActive] = useState<number | null>(null);
  const ticks = axisTicks(Math.max(...columns.map((c) => c.total)));
  const top = Math.max(...ticks);
  // As many decimals as the step needs: 0.0005 stays 0.0005.
  const digits = Math.min(6, Math.max(0, -Math.floor(Math.log10(ticks[1] ?? 1) + 1e-9)));
  // Name at most four columns, always the latest.
  const every = Math.ceil(columns.length / 4);
  const hovered = active == null ? null : columns[active];

  return (
    <div>
      <ul className="stats-legend">
        {parts.map((p) => <li key={p.key}><i style={{ background: p.color }} />{p.label}</li>)}
      </ul>
      <div className="stats-chart" style={{ height: CHART_HEIGHT }} onPointerLeave={() => setActive(null)}>
        <div className="stats-axis" aria-hidden="true">
          {ticks.map((t) => <span key={t} style={{ bottom: `${(t / top) * 100}%` }}>{t.toFixed(digits)}</span>)}
        </div>
        <div className="stats-plot">
          {ticks.map((t) => <hr key={t} style={{ bottom: `${(t / top) * 100}%` }} />)}
          {columns.map((c, i) => {
            const used = parts.filter((p) => c.parts[p.key] > 0);
            // In a very low bar the gaps between parts would hide the parts.
            const gap = (c.total / top) * CHART_HEIGHT > used.length * 6 ? 2 : 0;
            return (
            <div key={c.key} className="stats-slot" tabIndex={0} role="img"
              aria-label={`${c.name}: ${formatUsdc(c.total)} ${symbol}`}
              data-active={i === active || undefined}
              onPointerEnter={() => setActive(i)} onFocus={() => setActive(i)} onBlur={() => setActive(null)}>
              <div className="stats-bar" style={{ height: `${(c.total / top) * 100}%`, gap }}>
                {used.map((p) => (
                  <i key={p.key} style={{ flexGrow: c.parts[p.key] / c.total, background: p.color }} />
                ))}
              </div>
              {(columns.length - 1 - i) % every === 0 && <span className="stats-x" data-last={i === columns.length - 1 || undefined}>{c.name}</span>}
            </div>
            );
          })}
          {hovered && active != null && (
            <div className="stats-tip" style={active < columns.length / 2
              ? { left: `min(${((active + 1) / columns.length) * 100}%, 100% - 170px)` }
              : { right: `min(${(1 - active / columns.length) * 100}%, 100% - 170px)` }}>
              <strong>{formatUsdc(hovered.total)} {symbol}</strong>
              <span>{hovered.name}</span>
              {parts.filter((p) => hovered.parts[p.key] !== 0).map((p) => (
                <div key={p.key}><i style={{ background: p.color }} />{p.label}<b>{formatUsdc(hovered.parts[p.key])}</b></div>
              ))}
            </div>
          )}
        </div>
      </div>
    </div>
  );
}

function Table({ rows, parts, heading, showSettled, symbol }: {
  rows: Total[]; parts: Part[]; heading: string; showSettled: boolean; symbol: string;
}) {
  return (
    <div className="stats-scroll">
      <table>
        <thead>
          <tr>
            <th scope="col">{heading}</th>
            <th scope="col">Total ({symbol})</th>
            {showSettled && <th scope="col">Settled</th>}
            {parts.map((p) => <th scope="col" key={p.key}>{p.label}</th>)}
          </tr>
        </thead>
        <tbody>
          {rows.map((r) => (
            <tr key={r.key}>
              <th scope="row">{r.name}</th>
              <td><strong>{formatUsdc(r.total)}</strong></td>
              {showSettled && <td>{formatUsdc(r.settled)}</td>}
              {parts.map((p) => <td key={p.key}>{r.parts[p.key] === 0 ? "–" : formatUsdc(r.parts[p.key])}</td>)}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
