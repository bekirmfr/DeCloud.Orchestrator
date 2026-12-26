#!/usr/bin/env node
// Puts the payout contract (contracts/DeCloudPayouts.sol) on the test network and
// makes it ready to pay. install.sh runs it, and it does nothing when the server
// already has a payout contract. By hand, on the server, after an install:
//
//   sudo node tools/deploy-payouts.mjs
//
// It shows what it will do and asks before it sends anything:
//   1. move the platform fees out of the old escrow contract into the company
//      wallet, because suppliers are now paid from there;
//   2. deploy the contract, at most 1,000 USDC of withdrawals a day;
//   3. let the contract take up to 5,000 USDC from the company wallet, in total;
//   4. write the contract's address into the server's settings file.
// The address is written last. If it stops before that, run it again: the
// unfinished contract is never used, and no money or earnings are in it.
//
// The key comes from the server's own settings file and is never printed. For the
// test network only: with real money the company wallet is a shared one, whose key
// is on no server.
//
// contracts/DeCloudPayouts.bin is the compiled contract; CI fails when it is not
// exactly what the source compiles to.

import { appendFileSync, readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { createInterface } from "node:readline/promises";

const repo = new URL("../", import.meta.url);
const { ethers } = createRequire(new URL("src/Orchestrator/wwwroot-next/package.json", repo))("ethers");

const ENV_FILE = process.env.DECLOUD_ENV_FILE ?? "/etc/decloud/orchestrator.env";
const AMOY = "80002";
const DAILY_LIMIT = 1_000_000_000n; // 1,000 USDC
const APPROVED = 5_000_000_000n; // 5,000 USDC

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

if (settings.PayoutContractAddress) {
  console.log(`Payout contract: ${settings.PayoutContractAddress}`);
  process.exit(0);
}
if (settings.ChainId !== AMOY) stop(`this is for the test network (chain ${AMOY}) only, and the server uses chain ${settings.ChainId}.`);

const provider = new ethers.JsonRpcProvider(settings.RpcUrl, undefined, { batchMaxCount: 1 });
let wallet;
try { wallet = new ethers.Wallet(settings.OrchestratorPrivateKey, provider); } catch { stop("the server's key is missing or not valid."); }
if ((await provider.getNetwork()).chainId.toString() !== AMOY) stop("the network address in the settings leads to another chain.");
if (!same(wallet.address, settings.CompanyWalletAddress || wallet.address)) stop("the company wallet is not the server's wallet, so this script cannot act for it.");

const usdc = new ethers.Contract(settings.UsdcTokenAddress, [
  "function decimals() view returns (uint8)", "function balanceOf(address) view returns (uint256)",
  "function approve(address, uint256) returns (bool)",
], wallet);
const escrow = new ethers.Contract(settings.EscrowContractAddress, [
  "function owner() view returns (address)", "function platformFees() view returns (uint256)", "function withdrawPlatformFees(address, uint256)",
], wallet);
const payoutsAt = (address) => new ethers.Contract(address, [
  "function owner() view returns (address)", "function serverKey() view returns (address)",
  "function usdc() view returns (address)", "function dailyLimit() view returns (uint256)",
], wallet);

/** The contract at this address is ours, with the values we want. */
async function check(address) {
  if ((await provider.getCode(address)) === "0x") stop(`there is no contract at ${address}.`);
  const contract = payoutsAt(address);
  const [owner, serverKey, token, limit] = await Promise.all([contract.owner(), contract.serverKey(), contract.usdc(), contract.dailyLimit()])
    .catch(() => stop(`the contract at ${address} does not answer like a payout contract.`));
  if (!same(owner, wallet.address) || !same(serverKey, wallet.address) || !same(token, settings.UsdcTokenAddress) || limit !== DAILY_LIMIT)
    stop(`the contract at ${address} does not have the expected owner, server key, token and daily limit.`);
}

if (Number(await usdc.decimals()) !== 6) stop("the USDC token does not have 6 decimals.");
const fees = same(await escrow.owner(), wallet.address) ? await escrow.platformFees() : 0n;
const [gas, held] = await Promise.all([provider.getBalance(wallet.address), usdc.balanceOf(wallet.address)]);

console.log(`
Test network (Polygon Amoy)
  Company wallet and server key  ${wallet.address}
  It holds                       ${usdcText(held)} and ${Number(ethers.formatEther(gas)).toFixed(3)} POL for network fees

This will
  1. ${fees > 0n ? `move ${usdcText(fees)} of platform fees from the old contract to the company wallet` : "leave the old contract alone (no platform fees in it)"}
  2. deploy the payout contract, daily limit ${usdcText(DAILY_LIMIT)}
  3. let it take up to ${usdcText(APPROVED)} from the company wallet
  4. write its address into ${ENV_FILE}

Say yes only if DeCloud has no payout contract yet. If it has one, answer no and add
its address to that file: a second contract would start without anyone's earnings.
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
  const receipt = await tx.wait(2);
  if (receipt.status !== 1) stop(`"${what}" failed on the chain.`);
}

console.log();
if (fees > 0n) await done("platform fees", await escrow.withdrawPlatformFees(wallet.address, fees, await fee()));
const code = readFileSync(new URL("contracts/DeCloudPayouts.bin", repo), "utf8").trim();
const factory = new ethers.ContractFactory(["constructor(address usdc, address companyWallet, address serverKey, uint256 dailyLimit)"], code, wallet);
const contract = await factory.deploy(settings.UsdcTokenAddress, wallet.address, wallet.address, DAILY_LIMIT, await fee());
const address = await contract.getAddress();
await done("deploy", contract.deploymentTransaction());
await check(address);
await done("approve", await usdc.approve(address, APPROVED, await fee()));
appendFileSync(ENV_FILE, `\n# Where suppliers withdraw their earnings (tools/deploy-payouts.mjs)\nPayment__PayoutContractAddress=${address}\n`);

console.log(`
Payout contract: ${address}
The company wallet now holds ${usdcText(await usdc.balanceOf(wallet.address))}.
The server uses the contract from its next start.
`);
