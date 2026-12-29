#!/usr/bin/env node
// Empties the old escrow contract into the company wallet and closes it. Used once,
// on the test network, then deleted from the repository. On the server:
//
//   sudo node tools/retire-escrow.mjs
//
// Customers' balances in the old contract became credits on 25 December 2026, so the
// USDC behind them belongs in the company wallet. It has to come straight from the
// old contract: the server ignores that, while USDC sent from a customer's own
// wallet counts as buying new credits.
//
// It shows what it will do and asks before it sends anything:
//   1. withdraw the company wallet's own balance;
//   2. charge the balances of the wallets below, payable to the company wallet
//      (the contract puts 15% of a charge aside as platform fee), and withdraw both;
//   3. pause the contract, so that nobody pays into it by mistake.
// What suppliers earned in it stays there, and they can still withdraw it.
// If it stops halfway, run it again: it goes on from what the contract still holds.

import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { createInterface } from "node:readline/promises";

const repo = new URL("../", import.meta.url);
const { ethers } = createRequire(new URL("src/Orchestrator/wwwroot-next/package.json", repo))("ethers");

const ENV_FILE = process.env.DECLOUD_ENV_FILE ?? "/etc/decloud/orchestrator.env";
const AMOY = "80002";
const ESCROW = "0x628F413e7dD058d337D93B4444332dADC9E3F94f";
const CARRIED_OVER = [
  "0x86b8fE9ad3b4596a66b2C586F988A04f03be45F9",
  "0x8F71F4797437AD419f9A63d3b7F8B6b3aa90C66a",
];

const stop = (message) => { console.error(`\nStopped: ${message}`); process.exit(1); };
const usdcText = (n) => `${ethers.formatUnits(n, 6)} USDC`;
const same = (a, b) => ethers.getAddress(a) === ethers.getAddress(b);

// Settings as the server sees them: its settings file over appsettings.json.
const settings = JSON.parse(readFileSync(new URL("src/Orchestrator/appsettings.json", repo), "utf8").replace(/^\uFEFF/, "")).Payment;
let lines;
try { lines = readFileSync(ENV_FILE, "utf8").split("\n"); } catch (e) { stop(`cannot read ${ENV_FILE} (${e.code}). Run it with sudo on the Orchestrator server.`); }
for (const line of lines) {
  const [, name, value] = /^Payment__(\w+)=(.+?)\s*$/.exec(line) ?? [];
  if (name) settings[name] = value;
}

if (settings.ChainId !== AMOY) stop(`this is for the test network (chain ${AMOY}) only, and the server uses chain ${settings.ChainId}.`);
if (!same(settings.EscrowContractAddress, ESCROW)) stop("the server's old contract is another one, so its transfers would count as bought credits.");
if (!settings.PayoutContractAddress) stop("the server has no payout contract, so it still needs the old one.");

const provider = new ethers.JsonRpcProvider(settings.RpcUrl, undefined, { batchMaxCount: 1 });
let wallet;
try { wallet = new ethers.Wallet(settings.OrchestratorPrivateKey, provider); } catch { stop("the server's key is missing or not valid."); }
if ((await provider.getNetwork()).chainId.toString() !== AMOY) stop("the network address in the settings leads to another chain.");
if (!same(wallet.address, settings.CompanyWalletAddress || wallet.address)) stop("the company wallet is not the server's wallet, so this script cannot act for it.");

const usdc = new ethers.Contract(settings.UsdcTokenAddress, ["function balanceOf(address) view returns (uint256)"], provider);
const escrow = new ethers.Contract(ESCROW, [
  "function owner() view returns (address)", "function paused() view returns (bool)",
  "function getBalance(address) view returns (uint256)", "function getNodePayout(address) view returns (uint256)",
  "function platformFees() view returns (uint256)",
  "function withdrawBalance(uint256)", "function nodeWithdraw(uint256)", "function withdrawPlatformFees(address, uint256)",
  "function batchReportUsage(address[], address[], uint256[], string[])", "function pause()",
], wallet);
if (!same(await escrow.owner(), wallet.address)) stop("the server's wallet does not own the old contract.");

const read = async () => {
  const [own, payout, fees, paused, held, inWallet, ...balances] = await Promise.all([
    escrow.getBalance(wallet.address), escrow.getNodePayout(wallet.address), escrow.platformFees(), escrow.paused(),
    usdc.balanceOf(ESCROW), usdc.balanceOf(wallet.address), ...CARRIED_OVER.map((a) => escrow.getBalance(a)),
  ]);
  const open = CARRIED_OVER.map((address, i) => ({ address, amount: balances[i] })).filter((b) => b.amount > 0n);
  return { own, payout, fees, paused, held, inWallet, open, total: own + payout + fees + open.reduce((sum, b) => sum + b.amount, 0n) };
};

const before = await read();
if (before.total === 0n && before.paused) {
  console.log("The old contract is already empty of the company's money and closed. Nothing to do.");
  process.exit(0);
}
if (before.open.length > 0 && before.paused) stop("the old contract is paused, so balances in it cannot be charged.");

console.log(`
Test network (Polygon Amoy), old contract ${ESCROW}
  It holds  ${usdcText(before.held)}

This will move ${usdcText(before.total)} to the company wallet ${wallet.address}
  ${usdcText(before.own + before.payout + before.fees).padEnd(18)} the company's own
${before.open.map((b) => `  ${usdcText(b.amount).padEnd(18)} balance of ${b.address}, already turned into credits`).join("\n")}
and then close the old contract for payments.

${usdcText(before.held - before.total)} stays in it for others: earnings that suppliers can still withdraw
there, and balances of wallets that this script does not know.
`);
if (!process.stdin.isTTY) stop("this needs someone at the terminal to type yes.");
const prompt = createInterface({ input: process.stdin, output: process.stdout });
const answer = await prompt.question("Type yes to go on: ");
prompt.close();
if (answer.trim().toLowerCase() !== "yes") stop("nothing was sent.");

// Amoy refuses tips under 25 gwei.
async function fee() {
  const tip = ethers.parseUnits("30", "gwei");
  const base = (await provider.getBlock("latest")).baseFeePerGas ?? 0n;
  return { maxPriorityFeePerGas: tip, maxFeePerGas: base * 2n + tip };
}
async function done(what, tx) {
  console.log(`  ${what}: ${tx.hash}`);
  await tx.wait(2); // throws when the transaction fails
}

console.log();
try {
  if (before.own > 0n) await done("own balance", await escrow.withdrawBalance(before.own, await fee()));
  if (before.open.length > 0)
    await done("charge balances", await escrow.batchReportUsage(
      before.open.map((b) => b.address), before.open.map(() => wallet.address),
      before.open.map((b) => b.amount), before.open.map(() => "carried over as credits"), await fee()));
  const { payout, fees } = await read();
  if (payout > 0n) await done("charged balances", await escrow.nodeWithdraw(payout, await fee()));
  if (fees > 0n) await done("platform fees", await escrow.withdrawPlatformFees(wallet.address, fees, await fee()));
  if (!before.paused) await done("close", await escrow.pause(await fee()));
} catch (e) {
  stop(`${e.shortMessage ?? e.message}. Nothing is lost: run this again to go on.`);
}

const after = await read();
if (after.total > 0n || !after.paused) stop(`${usdcText(after.total)} is still in the old contract. Run this again to go on.`);
console.log(`
Done. The company wallet holds ${usdcText(after.inWallet)}, before it was ${usdcText(before.inWallet)}.
The old contract still holds ${usdcText(after.held)} for others, and is closed for payments.
`);
