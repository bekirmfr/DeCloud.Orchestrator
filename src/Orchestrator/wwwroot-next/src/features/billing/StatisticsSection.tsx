import { useState } from "react";
import type { Api } from "../../api/client";
import {
  PARTS, axisTicks, byPeriod, bySource, formatUsdc, useStatistics,
  type Period, type StatsKind, type Total,
} from "./useStatistics";
import "./statistics.css";

// Wallet page: spending per VM and earnings per node or template, by day, week
// or month, with what the money was for. The table carries every number the
// chart shows, so nothing depends on hover or colour.

const PERIODS: [Period, string, string][] = [
  ["Day", "Day", "last 30 days"],
  ["Week", "Week", "last 12 weeks"],
  ["Month", "Month", "last 12 months"],
];

function Choice<T extends string>({ label, value, options, onChange }: {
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

export function StatisticsSection({ api, symbol }: { api: Api; symbol: string }) {
  const [kind, setKind] = useState<StatsKind>("spending");
  const [period, setPeriod] = useState<Period>("Day");
  const [rowsBy, setRowsBy] = useState<"source" | "period">("source");
  const { data, isLoading, isError } = useStatistics(api, kind, period);

  const range = PERIODS.find(([p]) => p === period)![2];
  const label = (d: Date) => d.toLocaleDateString(undefined, period === "Month"
    ? { month: "short", year: "numeric" }
    : { day: "numeric", month: "short" });

  const sources = data ? bySource(data.rows) : [];
  const periods = data ? byPeriod(data.rows, data.starts, label) : [];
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
                : `Earned in the ${range} after the platform fee, ${formatUsdc(settled)} of it settled`}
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
    </section>
  );
}

type Part = (typeof PARTS)[number];
const CHART_HEIGHT = 200;

function Columns({ columns, parts, symbol }: { columns: Total[]; parts: Part[]; symbol: string }) {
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
