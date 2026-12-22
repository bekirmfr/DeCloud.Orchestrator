import { describe, expect, it } from "vitest";
import {
  axisTicks, byPeriod, bySource, formatUsdc, fromEarnings, fromSpending, periodStarts,
} from "../useStatistics";

const split = { cpu: 1, memory: 2, storage: 0, bandwidth: 0, gpu: 0, replication: 0 };

describe("periodStarts", () => {
  const now = new Date(2026, 2, 4, 15, 30); // Wednesday 4 March 2026

  it("covers 30 days ending today, across a month boundary", () => {
    const days = periodStarts("Day", now);
    expect(days).toHaveLength(30);
    expect(days[0]).toEqual(new Date(2026, 1, 3));
    expect(days[29]).toEqual(new Date(2026, 2, 4));
  });
  it("starts weeks on Monday", () => {
    const weeks = periodStarts("Week", now);
    expect(weeks).toHaveLength(12);
    expect(weeks.every((w) => w.getDay() === 1)).toBe(true);
    expect(weeks[11]).toEqual(new Date(2026, 2, 2));
    expect(periodStarts("Week", new Date(2026, 2, 8))[11]).toEqual(new Date(2026, 2, 2)); // Sunday
  });
  it("starts months on the first, across a year boundary", () => {
    const months = periodStarts("Month", now);
    expect(months[0]).toEqual(new Date(2025, 3, 1));
    expect(months[11]).toEqual(new Date(2026, 2, 1));
  });
});

describe("totals", () => {
  const [yesterday, today] = [new Date(2026, 2, 3), new Date(2026, 2, 4)];
  const web = fromSpending({ start: today.toISOString(), vmId: "a", vmName: "web", total: 3, resources: split, templateFees: 0, unspecified: 0 });
  const db = fromSpending({ start: today.toISOString(), vmId: "b", vmName: "db", total: 5, resources: split, templateFees: 2, unspecified: 0 });

  it("adds up per period and keeps empty periods", () => {
    const totals = byPeriod([web, db], [yesterday, today], (d) => String(d.getDate()));
    expect(totals.map((t) => [t.name, t.total])).toEqual([["3", 0], ["4", 8]]);
    expect(totals[1]?.parts.cpu).toBe(2);
    expect(totals[1]?.parts.templateFees).toBe(2);
  });
  it("adds up per VM, largest first", () => {
    expect(bySource([web, db, web, web]).map((t) => [t.name, t.total])).toEqual([["web", 9], ["db", 5]]);
  });
  it("counts what a template earned as template fees", () => {
    const row = fromEarnings({
      start: yesterday.toISOString(), source: "Template", sourceId: "t1", total: 1.7, settled: 1.7,
      resources: { ...split, cpu: 0, memory: 0 }, unspecified: 0,
    });
    expect(row.parts.templateFees).toBe(1.7);
    expect(row.parts.unspecified).toBe(0);
  });
});

describe("numbers", () => {
  it("picks round axis steps that reach the maximum", () => {
    expect(axisTicks(8)).toEqual([0, 2, 4, 6, 8]);
    expect(Math.max(...axisTicks(0.9))).toBeCloseTo(1);
    expect(axisTicks(0)).toEqual([0, 1]);
  });
  it("never shows a small charge as zero", () => {
    expect(formatUsdc(0)).toBe("0.00");
    expect(formatUsdc(12.345)).toBe("12.35");
    expect(formatUsdc(0.000107)).toBe("0.000107");
    expect(formatUsdc(0.003)).toBe("0.003");
    expect(formatUsdc(0.000001)).toBe("0.000001");
    expect(formatUsdc(0.0000001)).toBe("<0.000001");
  });
});
