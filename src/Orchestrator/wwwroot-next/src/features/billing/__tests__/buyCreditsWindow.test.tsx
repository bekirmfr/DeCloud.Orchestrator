// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { DepositModal } from "../DepositModal";

// The window must pay by what the server says now, not by what the tab learned earlier.

const COMPANY = "0x1111111111111111111111111111111111111111";
const settings = { chainName: "Test", explorerUrl: "", usdcTokenAddress: "0x2", escrowContractAddress: "0x3", chainId: "1", minDeposit: 1, requiredConfirmations: 1 };
const { api } = vi.hoisted(() => ({ api: vi.fn() }));

vi.mock("../../../auth/AuthProvider", () => ({
  useAuth: () => ({ api, wallet: { kind: "disconnected" }, getSigner: vi.fn() }),
}));

let root: Root;
let host: HTMLElement;

beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
});
afterEach(() => { act(() => root.unmount()); host.remove(); });

async function open(server: () => Promise<unknown>, known: unknown) {
  api.mockImplementation((path: string) => path === "/api/payment/deposit-info" ? server() : Promise.reject(new Error("unused")));
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  qc.setQueryData(["deposit-info"], known);
  await act(async () => {
    root.render(<QueryClientProvider client={qc}><DepositModal onClose={() => {}} /></QueryClientProvider>);
  });
  const input = host.querySelector("input")!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, "1");
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
  await act(async () => { await new Promise((r) => setTimeout(r, 20)); });
  return [...host.querySelectorAll("button")].find((b) => b.textContent === "Buy credits")!;
}

it("learns the company wallet although the tab was opened before the server had one", async () => {
  const button = await open(async () => ({ ...settings, companyWalletAddress: COMPANY }), settings);
  expect(button.disabled).toBe(false);
  expect(host.textContent).toContain("0x11111111…11111111");
});

it("does not pay by old settings when the server does not answer, and says so", async () => {
  const button = await open(async () => { throw new Error("down"); }, { ...settings, companyWalletAddress: COMPANY });
  expect(button.disabled).toBe(true);
  expect(host.querySelector("[role=alert]")!.textContent).toContain("did not answer");
});

it("says why when the server has no company wallet", async () => {
  const button = await open(async () => ({ ...settings, companyWalletAddress: "" }), settings);
  expect(button.disabled).toBe(true);
  expect(host.querySelector("[role=alert]")!.textContent).toContain("no wallet to pay to");
});
