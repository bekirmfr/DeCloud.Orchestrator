import { Contract, getAddress, parseUnits, formatUnits, type Signer } from "ethers";
import type { DepositInfoResponse } from "./useBalance";

// On-chain money flows, through the user's own wallet. The orchestrator never
// moves a user's funds.
//
//   • Buying credits is a plain USDC transfer to the company wallet.
//   • Earnings (node and template revenue) are withdrawn from the payout contract,
//     which takes the USDC from the company wallet. What was earned before that
//     contract is withdrawn from the old escrow contract.
//
// SAFETY:
//   • minimum amount, USDC balance, real decimals.
//   • EIP-1559 gas floors tuned for Polygon (×1.2, min 30 gwei, 50/30 fallback).
//   • network match — fail CLOSED (ask the user to switch) rather than auto-add
//     a chain with guessed params.
// The wallet is the final gate: it shows amount and receiver before the user signs.

const USDC_ABI = [
  "function transfer(address to, uint256 amount) returns (bool)",
  "function balanceOf(address account) view returns (uint256)",
  "function decimals() view returns (uint8)",
];
const ESCROW_ABI = [
  "function nodePendingPayouts(address) view returns (uint256)",
  "function nodeWithdraw(uint256 amount)",
];
const PAYOUT_ABI = [
  "function earningsOf(address payee) view returns (uint256 earned, uint256 withdrawn, uint256 available, uint256 waiting, uint256 freeAt)",
  "function leftToday() view returns (uint256)",
  "function dailyLimit() view returns (uint256)",
  "function withdraw(uint256 amount)",
];

export interface TxProgress {
  message: string;
  txHash?: string;
}

// ethers v6 types Contract methods dynamically (possibly-undefined), so we cast
// to explicit shapes. Overrides carry the EIP-1559 gas fields.
type Overrides = { maxFeePerGas: bigint; maxPriorityFeePerGas: bigint };
interface ContractTx { hash: string; wait(): Promise<unknown> }
interface UsdcContract {
  transfer(to: string, amount: bigint, overrides?: Overrides): Promise<ContractTx>;
  balanceOf(account: string): Promise<bigint>;
  decimals(): Promise<bigint>;
}
interface EscrowContract {
  nodePendingPayouts(addr: string): Promise<bigint>;
  nodeWithdraw(amount: bigint | number, overrides?: Overrides): Promise<ContractTx>;
}
interface PayoutContract {
  earningsOf(payee: string): Promise<[bigint, bigint, bigint, bigint, bigint]>;
  leftToday(): Promise<bigint>;
  dailyLimit(): Promise<bigint>;
  withdraw(amount: bigint, overrides?: Overrides): Promise<ContractTx>;
}

const usdcContract = (signer: Signer, config: DepositInfoResponse) =>
  new Contract(config.usdcTokenAddress, USDC_ABI, signer) as unknown as UsdcContract;
const escrowContract = (signer: Signer, config: DepositInfoResponse) =>
  new Contract(config.escrowContractAddress, ESCROW_ABI, signer) as unknown as EscrowContract;
const payoutContract = (signer: Signer, config: DepositInfoResponse) =>
  new Contract(config.payoutContractAddress, PAYOUT_ABI, signer) as unknown as PayoutContract;

export class WrongNetwork extends Error {}

/** Fail closed on the wrong network — the user switches in their wallet. */
async function assertNetwork(signer: Signer, config: DepositInfoResponse): Promise<void> {
  const net = await signer.provider!.getNetwork();
  if (net.chainId.toString() !== String(config.chainId)) {
    throw new WrongNetwork(`Your wallet is on another network. Switch it to ${config.chainName} and try again.`);
  }
}

/** EIP-1559 gas with Polygon floors. Ported verbatim from payment.js getGasPrice. */
async function gasOverrides(signer: Signer): Promise<Overrides> {
  const MIN = parseUnits("30", "gwei");
  const FALLBACK_MAX = parseUnits("50", "gwei");
  const FALLBACK_PRIO = parseUnits("30", "gwei");
  try {
    const fee = await signer.provider!.getFeeData();
    if (fee.maxFeePerGas != null && fee.maxPriorityFeePerGas != null) {
      let maxFee = (fee.maxFeePerGas * 120n) / 100n;
      let prio = (fee.maxPriorityFeePerGas * 120n) / 100n;
      if (prio < MIN) prio = FALLBACK_PRIO;
      if (maxFee < MIN) maxFee = FALLBACK_MAX;
      if (maxFee < prio) maxFee = prio;
      return { maxFeePerGas: maxFee, maxPriorityFeePerGas: prio };
    }
  } catch { /* fall through to fallback */ }
  return { maxFeePerGas: FALLBACK_MAX, maxPriorityFeePerGas: FALLBACK_PRIO };
}

/**
 * Buy credits: send USDC from the user's wallet to the company wallet. It is an
 * ordinary token transfer; the orchestrator sees it on the chain and adds the
 * credits once it is final. Credits are spent on DeCloud only and are not paid
 * out again, so the amount is shown to the user before they sign.
 */
export async function buyCredits(
  signer: Signer,
  config: DepositInfoResponse,
  amount: string,
  onProgress: (p: TxProgress) => void = () => {},
): Promise<{ txHash: string }> {
  // Fail closed: without a company wallet there is nowhere safe to send money.
  if (!config.companyWalletAddress) throw new Error("Credits cannot be bought right now.");
  const usdc = usdcContract(signer, config);

  onProgress({ message: "Checking network…" });
  await assertNetwork(signer, config);

  const amountNum = parseFloat(amount);
  if (isNaN(amountNum) || amountNum <= 0) throw new Error("Enter a valid amount.");
  const min = config.minDeposit || 1;
  if (amountNum < min) throw new Error(`The smallest purchase costs ${min} USDC.`);

  const gas = await gasOverrides(signer);
  const decimals = Number(await usdc.decimals());
  const amountWei = parseUnits(amount, decimals);

  onProgress({ message: "Checking USDC balance…" });
  const held = await usdc.balanceOf(await signer.getAddress());
  if (held < amountWei) {
    throw new Error(`Insufficient USDC — you have ${formatUnits(held, decimals)}, need ${amount}.`);
  }

  onProgress({ message: "Buy credits — confirm in your wallet." });
  const tx = await usdc.transfer(getAddress(config.companyWalletAddress), amountWei, gas);
  onProgress({ message: "Waiting for confirmation…", txHash: tx.hash });
  await tx.wait();
  onProgress({ message: "Payment confirmed.", txHash: tx.hash });
  return { txHash: tx.hash };
}

/** What a supplier's wallet earned, as the payout contract counts it. Amounts in the token's smallest unit. */
export interface PayoutEarnings {
  earned: bigint;
  withdrawn: bigint;
  /** Can be withdrawn now, as far as today's limit allows. */
  available: bigint;
  /** Added less than 24 hours ago. */
  waiting: bigint;
  /** When the waiting part can be withdrawn; null when nothing waits. */
  freeAt: Date | null;
  /** What all suppliers together can still withdraw today (UTC). */
  leftToday: bigint;
  dailyLimit: bigint;
}
export interface Earnings {
  /** Null while the server has no payout contract. */
  payouts: PayoutEarnings | null;
  /** Earned before the payout contract, still in the old escrow contract. */
  inOldContract: bigint;
  decimals: number;
}

export async function readEarnings(signer: Signer, config: DepositInfoResponse): Promise<Earnings> {
  await assertNetwork(signer, config);
  const me = await signer.getAddress();
  const [payouts, inOldContract, decimals] = await Promise.all([
    config.payoutContractAddress ? readPayouts(payoutContract(signer, config), me) : null,
    config.escrowContractAddress ? escrowContract(signer, config).nodePendingPayouts(me) : 0n,
    usdcContract(signer, config).decimals(),
  ]);
  return { payouts, inOldContract, decimals: Number(decimals) };
}

async function readPayouts(contract: PayoutContract, payee: string): Promise<PayoutEarnings> {
  const [[earned, withdrawn, available, waiting, freeAt], leftToday, dailyLimit] = await Promise.all([
    contract.earningsOf(payee), contract.leftToday(), contract.dailyLimit(),
  ]);
  return {
    earned, withdrawn, available, waiting, leftToday, dailyLimit,
    freeAt: freeAt === 0n ? null : new Date(Number(freeAt) * 1000),
  };
}

/** The most one withdrawal can take now. */
export const withdrawable = (e: PayoutEarnings): bigint => (e.available < e.leftToday ? e.available : e.leftToday);

/** A typed amount in the token's smallest unit, or null when it isn't a plain positive amount. */
export function toUnits(amount: string, decimals: number): bigint | null {
  if (!/^(\d+\.?\d*|\.\d+)$/.test(amount)) return null;
  try {
    const units = parseUnits(amount, decimals);
    return units > 0n ? units : null;
  } catch { return null; } // more decimals than the token has
}

/** Withdraw earnings from the payout contract: all of them or a part. */
export async function withdrawEarnings(
  signer: Signer,
  config: DepositInfoResponse,
  amount: bigint,
  onProgress: (p: TxProgress) => void = () => {},
): Promise<{ txHash: string }> {
  const contract = payoutContract(signer, config);
  await assertNetwork(signer, config);

  // The limit is shared, so it can have shrunk since the page was drawn.
  const now = await readPayouts(contract, await signer.getAddress());
  if (amount > withdrawable(now)) {
    throw new Error(amount > now.available
      ? "You don't have that much to withdraw anymore. Close this window and look again."
      : "Others have used today's limit in the meantime. Take less, or come back tomorrow.");
  }
  const gas = await gasOverrides(signer);
  onProgress({ message: "Withdraw earnings: confirm in your wallet." });
  try {
    return await confirmed(contract.withdraw(amount, gas), onProgress);
  } catch (e) {
    // The amount was right a moment ago, so what is left is a company wallet without enough USDC.
    if ((e as { code?: unknown })?.code !== "CALL_EXCEPTION") throw e;
    throw new Error("The payout did not go through, probably because the company wallet has to be refilled. Your earnings are still there. Please try again later.");
  }
}

/** Withdraw everything that is left in the old escrow contract (0 = all of it). */
export async function withdrawFromOldContract(
  signer: Signer,
  config: DepositInfoResponse,
  onProgress: (p: TxProgress) => void = () => {},
): Promise<{ txHash: string }> {
  await assertNetwork(signer, config);
  const gas = await gasOverrides(signer);
  onProgress({ message: "Withdraw earnings: confirm in your wallet." });
  return confirmed(escrowContract(signer, config).nodeWithdraw(0, gas), onProgress);
}

async function confirmed(sent: Promise<ContractTx>, onProgress: (p: TxProgress) => void): Promise<{ txHash: string }> {
  const tx = await sent;
  onProgress({ message: "Waiting for confirmation…", txHash: tx.hash });
  await tx.wait();
  return { txHash: tx.hash };
}

/** The connected wallet's own USDC, which credits can be bought with. */
export async function readWalletUsdc(
    signer: Signer,
    config: DepositInfoResponse,
): Promise<number> {
    const usdc = usdcContract(signer, config);
    const addr = await signer.getAddress();
    const decimals = Number(await usdc.decimals());
    return Number(formatUnits(await usdc.balanceOf(addr), decimals));
}

/**
 * Register the USDC token in the user's wallet (EIP-747 wallet_watchAsset) so it
 * shows up in their asset list. This adds VISIBILITY, not funds: the wallet shows
 * a confirmation the user accepts or rejects — we cannot add anything without it.
 * Returns true if the wallet reports the token was added.
 */
export async function addUsdcToWallet(
    signer: Signer,
    config: DepositInfoResponse,
    symbol = "USDC",
): Promise<boolean> {
    // ethers' Provider type doesn't declare send(); the BrowserProvider under it
    // does, and forwards object params straight to the wallet's EIP-1193 request().
    const provider = signer.provider as unknown as
        | { send(method: string, params: Record<string, unknown>): Promise<unknown> }
        | null;
    if (!provider || typeof provider.send !== "function") {
        throw new Error("Your wallet doesn't support adding tokens automatically.");
    }
    const usdc = usdcContract(signer, config);
    let decimals = 6;
    try { decimals = Number(await usdc.decimals()); } catch { /* USDC is 6dp */ }
    // wallet_watchAsset params are an OBJECT, not the usual array (EIP-747).
    const added = await provider.send("wallet_watchAsset", {
        type: "ERC20",
        options: { address: config.usdcTokenAddress, symbol, decimals },
    });
    return added === true;
}