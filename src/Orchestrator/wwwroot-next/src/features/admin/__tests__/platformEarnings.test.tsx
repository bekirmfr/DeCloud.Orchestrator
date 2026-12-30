// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AdminEarningsPage } from "../AdminEarningsPage";
import { fromEarnings, periodStarts, platformText } from "../../billing/useStatistics";

const { api } = vi.hoisted(() => ({ api: vi.fn() }));
vi.mock("../../../auth/AuthProvider", () => ({ useAuth: () => ({ api }) }));

const split = { cpu: 0, memory: 0, storage: 0, bandwidth: 0, gpu: 0, replication: 0 };
const today = periodStarts("Day")[29]!.toISOString();
const rows = [
  { start: today, source: "Node" as const, sourceId: "n1", sourceName: "Alpha", total: 1.5, settled: 0, resources: { ...split, cpu: 1.5 }, relay: 0, unspecified: 0 },
  { start: today, source: "Template" as const, sourceId: "t1", sourceName: '=HYPERLINK("x")', total: 0.3, settled: 0, resources: split, relay: 0, unspecified: 0 },
];
const checks: Record<string, unknown> = {
  "/api/payment/ledger-check": { checkedAt: today, owed: 4, companyBalance: 17.5 },
  "/api/payment/books-check": { platformFee: 9.25, creditsOutstanding: 11 },
  "/api/payment/balance": { tokenSymbol: "USDC" },
};

let root: Root;
let host: HTMLElement;
beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
});
afterEach(() => { act(() => root.unmount()); host.remove(); });

async function show(answers: Record<string, unknown>) {
  api.mockImplementation(async (url: string) => (url.startsWith("/api/payment/platform-earnings?") ? rows : answers[url]));
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  await act(async () => { root.render(<QueryClientProvider client={qc}><AdminEarningsPage /></QueryClientProvider>); });
  await act(async () => { await new Promise((r) => setTimeout(r, 20)); });
}

describe("platform earnings", () => {
  it("adds up the fees and keeps other people's money apart, in closed details", async () => {
    await show(checks);
    expect(host.querySelector(".stats-total")!.textContent).toBe("1.80 USDC");
    expect([...host.querySelectorAll("details")].map((d) => d.open)).toEqual([false, false]);
    expect(host.textContent).toContain("Owed to suppliers4.00 USDC");
    expect(host.textContent).toContain("Bought credits not used yet11.00 USDC");
    expect(host.textContent).toContain("Left after both2.50 USDC");
    expect(host.textContent).toContain("since the start9.25 USDC");
  });

  it("shows earned credits apart: no money came in for them, and none goes out", async () => {
    const books = checks["/api/payment/books-check"] as object;
    await show({ ...checks, "/api/payment/books-check": { ...books, creditsOutstanding: 15, earnedAdded: 10, earnedOutstanding: 4 } });
    expect(host.textContent).toContain("Bought credits not used yet11.00 USDC");
    expect(host.textContent).toContain("Left after both2.50 USDC");
    expect(host.textContent).toContain("Earned credits used, no income6.00");
    expect(host.textContent).toContain("Earned credits not used yet4.00");
  });

  it("says so while the server has not checked the wallet yet", async () => {
    await show({ ...checks, "/api/payment/ledger-check": null });
    expect(host.textContent).toContain("after the server's first check");
  });

  it("exports names that cannot run as a formula", () => {
    const text = platformText(rows.map(fromEarnings), "USDC", ",").split("\r\n");
    expect(text[1]).toBe(`${today},"Alpha",1.5,1.5,0,0,0,0,0,0,0,0`);
    expect(text[2]).toContain(`"'=HYPERLINK(""x"")",0.3`);
  });
});
