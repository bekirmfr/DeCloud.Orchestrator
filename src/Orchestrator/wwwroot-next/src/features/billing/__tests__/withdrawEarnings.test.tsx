// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { EarningsSection } from "../EarningsSection";
import { WrongNetwork, toUnits, type Earnings, type PayoutEarnings } from "../paymentClient";
import { unitsText } from "../useEarnings";

const { readEarnings, withdrawEarnings, withdrawFromOldContract, api } = vi.hoisted(() => ({
  readEarnings: vi.fn(),
  withdrawEarnings: vi.fn(async () => ({ txHash: "0xabc" })),
  withdrawFromOldContract: vi.fn(async () => ({ txHash: "0xdef" })),
  api: vi.fn(async () => []),
}));
vi.mock("../../../auth/AuthProvider", () => ({
  useAuth: () => ({ api, wallet: { kind: "connected", address: "0x5" }, getSigner: vi.fn(async () => "signer") }),
}));
vi.mock("../paymentClient", async (original) => ({
  ...(await original<typeof import("../paymentClient")>()), readEarnings, withdrawEarnings, withdrawFromOldContract,
}));

const info = {
  chainName: "Test", explorerUrl: "", usdcTokenAddress: "0x2", escrowContractAddress: "0x3", payoutContractAddress: "0x4",
  companyWalletAddress: "0x1", chainId: "1", minDeposit: 1, requiredConfirmations: 1,
};
const usdc = (n: number) => BigInt(Math.round(n * 1e6));
const payouts = (over: Partial<PayoutEarnings> = {}): PayoutEarnings => ({
  earned: usdc(20), withdrawn: usdc(0), available: usdc(12.345678), waiting: 0n, freeAt: null,
  leftToday: usdc(1000), dailyLimit: usdc(1000), ...over,
});

let root: Root;
let host: HTMLElement;
beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  vi.clearAllMocks();
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
});
afterEach(() => { act(() => root.unmount()); host.remove(); });

async function show(earnings: Omit<Earnings, "decimals">) {
  readEarnings.mockResolvedValue({ ...earnings, decimals: 6 });
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  await act(async () => { root.render(<QueryClientProvider client={qc}><EarningsSection info={info} symbol="USDC" /></QueryClientProvider>); });
  await act(async () => { await new Promise((r) => setTimeout(r, 20)); });
}
const button = (text: string) => [...host.querySelectorAll("button")].find((b) => b.textContent!.startsWith(text));
const press = (text: string) => act(async () => { button(text)!.click(); });
async function type(value: string) {
  const input = host.querySelector("input")!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, value);
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
}

describe("withdrawing earnings", () => {
  it("offers all of it, to the last digit", async () => {
    await show({ payouts: payouts(), inOldContract: 0n });
    expect(host.textContent).toContain("Ready to withdraw12.34 USDC");
    expect(host.textContent).not.toContain("old contract");
    await press("Withdraw earnings");
    await press("Withdraw 12.34 USDC");
    expect(withdrawEarnings).toHaveBeenCalledWith("signer", info, 12_345_678n, expect.any(Function));
    expect(host.textContent).toContain("12.34 USDC is in your wallet");
  });

  it("takes a part, but not more than there is", async () => {
    await show({ payouts: payouts(), inOldContract: 0n });
    await press("Withdraw earnings");
    await type("12.345679");
    expect(button("Withdraw 12.34")!.disabled).toBe(true);
    expect(host.textContent).toContain("at most 12.34 USDC");
    await type("2,5");
    await press("Withdraw 2.50 USDC");
    expect(withdrawEarnings).toHaveBeenCalledWith("signer", info, 2_500_000n, expect.any(Function));
  });

  it("stays within what is left of the shared daily limit", async () => {
    await show({ payouts: payouts({ leftToday: usdc(4) }), inOldContract: 0n });
    expect(host.textContent).toContain("4.00 USDC of it today");
    await press("Withdraw earnings");
    expect(host.querySelector("input")!.value).toBe("4");
    expect(host.textContent).toContain("take the rest tomorrow");
  });

  it("shows what waits and offers nothing before it is ready", async () => {
    await show({ payouts: payouts({ available: 0n, waiting: usdc(5), freeAt: new Date(2026, 11, 27, 9, 41) }), inOldContract: 0n });
    expect(host.textContent).toContain("Waiting5.00 USDCready ");
    expect(button("Withdraw earnings")!.disabled).toBe(true);
  });

  it("keeps the old contract's button only while something is in it", async () => {
    await show({ payouts: payouts(), inOldContract: usdc(3) });
    await press("Withdraw these too");
    expect(withdrawFromOldContract).toHaveBeenCalledOnce();
  });

  it("asks for the right network instead of showing nothing", async () => {
    readEarnings.mockRejectedValue(new WrongNetwork("Switch it to Test and try again."));
    const qc = new QueryClient();
    await act(async () => { root.render(<QueryClientProvider client={qc}><EarningsSection info={info} symbol="USDC" /></QueryClientProvider>); });
    await vi.waitFor(() => expect(host.querySelector("[role=alert]")?.textContent).toBe("Switch it to Test and try again."), 3000);
  });

  it("works without a payout contract, as before the switch", async () => {
    await show({ payouts: null, inOldContract: usdc(3) });
    expect(host.textContent).not.toContain("Ready to withdraw");
    await press("Withdraw earnings");
    expect(withdrawFromOldContract).toHaveBeenCalledOnce();
    expect(withdrawEarnings).not.toHaveBeenCalled();
  });
});

describe("amounts", () => {
  it("accepts only plain positive amounts the token can hold", () => {
    expect(toUnits("1.5", 6)).toBe(1_500_000n);
    expect(toUnits(".000001", 6)).toBe(1n);
    for (const bad of ["", "0", "-1", "1e3", "0x10", "1.2.3", "0.0000001", "abc"]) expect(toUnits(bad, 6)).toBeNull();
  });
  it("never rounds up", () => {
    expect(unitsText(999_999n, 6)).toBe("0.99");
    expect(unitsText(5_000n, 6)).toBe("0.005");
    expect(unitsText(0n, 6)).toBe("0.00");
  });
});
