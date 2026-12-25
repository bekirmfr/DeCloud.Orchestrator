import { Contract, getAddress, parseUnits, formatUnits, type Signer } from "ethers";
import type { DepositInfoResponse } from "./useBalance";

// On-chain money flows, through the user's own wallet. The orchestrator never
// moves a user's funds.
//
//   • Buying credits is a plain USDC transfer to the company wallet.
//   • Earnings (node and template revenue) are withdrawn from the escrow contract.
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
  "function owner() view returns (address)",
  "function platformFees() view returns (uint256)",
  "function withdrawPlatformFees(address to, uint256 amount)",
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
  owner(): Promise<string>;
  platformFees(): Promise<bigint>;
  withdrawPlatformFees(to: string, amount: bigint, overrides?: Overrides): Promise<ContractTx>;
}

function contracts(signer: Signer, config: DepositInfoResponse): { usdc: UsdcContract; escrow: EscrowContract } {
  return {
    usdc: new Contract(config.usdcTokenAddress, USDC_ABI, signer) as unknown as UsdcContract,
    escrow: new Contract(config.escrowContractAddress, ESCROW_ABI, signer) as unknown as EscrowContract,
  };
}

/** Fail closed on the wrong network — the user switches in their wallet. */
async function assertNetwork(signer: Signer, config: DepositInfoResponse): Promise<void> {
  const net = await signer.provider!.getNetwork();
  if (net.chainId.toString() !== String(config.chainId)) {
    throw new Error(`Wrong network — switch your wallet to ${config.chainName} (chain ${config.chainId}) and retry.`);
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
  const { usdc } = contracts(signer, config);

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

/** Withdraw earned payouts (node/template revenue). 0 = full balance (v3 contract). */
export async function withdrawEarnings(
  signer: Signer,
  config: DepositInfoResponse,
  onProgress: (p: TxProgress) => void = () => {},
): Promise<{ txHash: string }> {
  const { escrow } = contracts(signer, config);
  await assertNetwork(signer, config);
  const gas = await gasOverrides(signer);
  onProgress({ message: "Withdraw earnings — confirm in your wallet." });
  const tx = await escrow.nodeWithdraw(0, gas);
  onProgress({ message: "Waiting for confirmation…", txHash: tx.hash });
  await tx.wait();
  onProgress({ message: "Withdrawal confirmed.", txHash: tx.hash });
  return { txHash: tx.hash };
}

/** Platform fees held by the escrow, or null when this wallet is not its owner.
 *  Only decides what to show; the contract itself refuses anyone else. */
export async function readPlatformFees(signer: Signer, config: DepositInfoResponse): Promise<number | null> {
  const { usdc, escrow } = contracts(signer, config);
  const [owner, me] = await Promise.all([escrow.owner(), signer.getAddress()]);
  if (getAddress(owner) !== getAddress(me)) return null;
  return Number(formatUnits(await escrow.platformFees(), Number(await usdc.decimals())));
}

/** Withdraw all platform fees to the owner's wallet. This call has no "0 = all",
 *  so it sends the exact amount; fees can only grow before it is mined. */
export async function withdrawPlatformFees(
  signer: Signer,
  config: DepositInfoResponse,
  onProgress: (p: TxProgress) => void = () => {},
): Promise<{ txHash: string }> {
  const { escrow } = contracts(signer, config);
  await assertNetwork(signer, config);
  const amount = await escrow.platformFees();
  if (amount === 0n) throw new Error("There are no platform fees to withdraw.");
  const gas = await gasOverrides(signer);
  onProgress({ message: "Withdraw platform fees — confirm in your wallet." });
  const tx = await escrow.withdrawPlatformFees(await signer.getAddress(), amount, gas);
  onProgress({ message: "Waiting for confirmation…", txHash: tx.hash });
  await tx.wait();
  return { txHash: tx.hash };
}

/** On-chain read for display: earnings that can be withdrawn, in USDC units. */
export async function readOnChain(
  signer: Signer,
  config: DepositInfoResponse,
): Promise<{ pendingPayout: number }> {
  const { usdc, escrow } = contracts(signer, config);
  const addr = await signer.getAddress();
  const decimals = Number(await usdc.decimals());
  return { pendingPayout: Number(formatUnits(await escrow.nodePendingPayouts(addr), decimals)) };
}

/** The connected wallet's own USDC, which credits can be bought with. */
export async function readWalletUsdc(
    signer: Signer,
    config: DepositInfoResponse,
): Promise<number> {
    const { usdc } = contracts(signer, config);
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
    const { usdc } = contracts(signer, config);
    let decimals = 6;
    try { decimals = Number(await usdc.decimals()); } catch { /* USDC is 6dp */ }
    // wallet_watchAsset params are an OBJECT, not the usual array (EIP-747).
    const added = await provider.send("wallet_watchAsset", {
        type: "ERC20",
        options: { address: config.usdcTokenAddress, symbol, decimals },
    });
    return added === true;
}