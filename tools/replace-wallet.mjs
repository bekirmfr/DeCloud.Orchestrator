#!/usr/bin/env node
// Moves everything the server's wallet has and may do to a new wallet. Used by
// 'sudo decloud secrets replace wallet', which afterwards makes the server use the new one.
//
//   replace-wallet.mjs address   prints the new wallet's address
//   replace-wallet.mjs move      shows the plan, asks, and moves
//   replace-wallet.mjs late <block>   lists what customers paid to the old wallet since then
//
// The new key comes in DECLOUD_NEW_KEY, the old one from the server's settings file. Neither
// is printed. Every step looks at the chain first and does only what is missing, so after an
// interruption it can simply run again, with the same new key.
//
// For the test network only, like deploy-payouts.mjs: with real money the company wallet is a
// shared one, whose key is on no server.

import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { createInterface } from "node:readline/promises";

const repo = new URL("../", import.meta.url);
const { ethers } = createRequire(new URL("src/Orchestrator/wwwroot-next/package.json", repo))("ethers");

const ENV_FILE = process.env.DECLOUD_ENV_FILE ?? "/etc/decloud/orchestrator.env";
const AMOY = "80002";
const APPROVED = 5_000_000_000n; // 5,000 USDC, as in deploy-payouts.mjs
const FEES = ethers.parseEther("0.1"); // stays in the old wallet for the fees of its own steps

const stop = (message) => { console.error(`\nStopped: ${message}`); process.exit(1); };
const usdcText = (n) => `${ethers.formatUnits(n, 6)} USDC`;
const polText = (n) => `${Number(ethers.formatEther(n)).toFixed(3)} POL`;
const same = (a, b) => ethers.getAddress(a) === ethers.getAddress(b);

const [action, sinceBlock] = process.argv.slice(2);
let next;
try { next = new ethers.Wallet((process.env.DECLOUD_NEW_KEY ?? "").trim()); }
catch { if (action !== "late") stop("that is not a wallet's private key (64 characters, 0 to 9 and a to f)."); }
if (action === "address") { console.log(next.address); process.exit(0); }

const settings = JSON.parse(readFileSync(new URL("src/Orchestrator/appsettings.json", repo), "utf8").replace(/^\uFEFF/, "")).Payment;
let lines;
try { lines = readFileSync(ENV_FILE, "utf8").split("\n"); } catch (e) { stop(`cannot read ${ENV_FILE} (${e.code}).`); }
for (const line of lines) {
  const [, name, value] = /^Payment__(\w+)=(.+?)\s*$/.exec(line) ?? [];
  if (name) settings[name] = value;
}
if (settings.ChainId !== AMOY) stop(`this is for the test network (chain ${AMOY}) only, and the server uses chain ${settings.ChainId}.`);

const provider = new ethers.JsonRpcProvider(settings.RpcUrl, undefined, { batchMaxCount: 1 });
if ((await provider.getNetwork()).chainId.toString() !== AMOY) stop("the network address in the settings leads to another chain.");
const usdc = new ethers.Contract(settings.UsdcTokenAddress, [
  "function balanceOf(address) view returns (uint256)", "function allowance(address, address) view returns (uint256)",
  "function approve(address, uint256) returns (bool)", "function transfer(address, uint256) returns (bool)",
  "event Transfer(address indexed from, address indexed to, uint256 value)",
], provider);
const paymentsTo = async (wallet, from, to) =>
  (await usdc.queryFilter(usdc.filters.Transfer(null, wallet), from, to)).filter((t) => t.args.value > 0n);

if (action === "late") {
  // By now the server uses the new wallet, and the one before is the newest former one.
  const former = (settings.FormerCompanyWallets ?? "").split(",").at(-1).trim();
  const late = former ? await paymentsTo(former, Number(sinceBlock), "latest") : [];
  for (const t of late) console.log(`  ${usdcText(t.args.value)} from ${t.args.from} in ${t.transactionHash}`);
  process.exit(0);
}
if (action !== "move") stop("say what to do: address, move or late.");

let old;
try { old = new ethers.Wallet(settings.OrchestratorPrivateKey, provider); } catch { stop("the server's key is missing or not valid."); }
next = next.connect(provider);
if (same(old.address, next.address)) stop("that is the wallet the server already uses.");
if (!same(old.address, settings.CompanyWalletAddress || old.address)) stop("the company wallet is not the server's wallet, so this script cannot act for it.");

const payouts = settings.PayoutContractAddress && new ethers.Contract(settings.PayoutContractAddress, [
  "function owner() view returns (address)", "function pendingOwner() view returns (address)",
  "function serverKey() view returns (address)", "function setServerKey(address)",
  "function transferOwnership(address)", "function acceptOwnership()",
], provider);
const roles = async () => {
  const [owner, pending, serverKey] = await Promise.all([payouts.owner(), payouts.pendingOwner(), payouts.serverKey()]);
  return { owner, pending, serverKey };
};
if (payouts) {
  const { owner, pending, serverKey } = await roles();
  for (const [what, who] of [["owner", owner], ["next owner", pending], ["server key", serverKey]])
    if (who !== ethers.ZeroAddress && !same(who, old.address) && !same(who, next.address))
      stop(`the payout contract's ${what} is ${who}, which is neither the old wallet nor the new one.\nIf you started before with another new wallet, use that one.`);
}

const [oldPol, oldUsdc, newPol, newUsdc] = await Promise.all([
  provider.getBalance(old.address), usdc.balanceOf(old.address), provider.getBalance(next.address), usdc.balanceOf(next.address)]);
console.log(`
Test network (Polygon Amoy)
  Old wallet  ${old.address}   ${usdcText(oldUsdc)}, ${polText(oldPol)}
  New wallet  ${next.address}   ${usdcText(newUsdc)}, ${polText(newPol)}

This will
  1. move the POL (for network fees) and the USDC to the new wallet${payouts ? `
  2. let the payout contract pay suppliers from the new wallet
  3. make the new wallet the contract's owner and server key` : ""}
`);
if (!process.stdin.isTTY) stop("this needs someone at the terminal to type yes.");
const prompt = createInterface({ input: process.stdin, output: process.stdout });
const answer = await prompt.question("Type yes to go on: ");
prompt.close();
if (answer.trim().toLowerCase() !== "yes") stop("nothing was sent.");
console.log();

// Amoy refuses tips under 25 gwei.
async function fee() {
  const tip = ethers.parseUnits("30", "gwei");
  const base = (await provider.getBlock("latest")).baseFeePerGas ?? 0n;
  return { maxPriorityFeePerGas: tip, maxFeePerGas: base * 2n + tip };
}
async function send(what, make) {
  const tx = await make(await fee());
  console.log(`  ${what}: ${tx.hash}`);
  const receipt = await tx.wait(2);
  if (receipt.status !== 1) stop(`"${what}" failed on the chain.`);
}
async function until(what, isSo) {
  for (let told = false; !(await isSo()); told = true) {
    if (!told) console.log(`  Waiting ${what} ...`);
    await new Promise((r) => setTimeout(r, 4000));
  }
}

// The server signs with the old key too, and both must not use the same number.
await until("for the server's last transaction", async () =>
  (await provider.getTransactionCount(old.address, "pending")) === (await provider.getTransactionCount(old.address, "latest")));
// The server counts a payment once it is deep enough, and after the change it no longer looks
// at the old wallet. So let it count the ones on their way first; it looks every 30 seconds.
const depth = Number(settings.RequiredConfirmations) + 30;
await until("until the server has counted the newest payments of customers", async () => {
  const now = await provider.getBlockNumber();
  return (await paymentsTo(old.address, Math.max(0, now - depth), now)).length === 0;
});
const from = await provider.getBlockNumber();

if (payouts) {
  // First of all, though it changes nothing until the new wallet takes the contract at the end:
  // it marks the wallet that was chosen, so another one is refused if this has to run again.
  const { owner, pending } = await roles();
  if (!same(owner, next.address) && !same(pending, next.address))
    await send("the contract is offered to the new wallet", (f) => payouts.connect(old).transferOwnership(next.address, f));
}
const spare = oldPol > FEES * 2n ? oldPol - FEES : newPol === 0n ? oldPol / 2n : 0n;
if (spare > 0n) await send("POL to the new wallet", async (f) => old.sendTransaction({ to: next.address, value: spare, ...f }));
if (payouts) {
  const wanted = (await usdc.allowance(old.address, payouts.target)) || APPROVED;
  if ((await usdc.allowance(next.address, payouts.target)) < wanted)
    await send("the contract may pay from the new wallet", (f) => usdc.connect(next).approve(payouts.target, wanted, f));
}
const held = await usdc.balanceOf(old.address);
if (held > 0n) await send("USDC to the new wallet", (f) => usdc.connect(old).transfer(next.address, held, f));
if (payouts) {
  let { owner, serverKey } = await roles();
  if (!same(serverKey, next.address))
    await send("the new server key", (f) => payouts.connect(same(owner, next.address) ? next : old).setServerKey(next.address, f));
  if (!same(owner, next.address)) await send("the new wallet takes the contract", (f) => payouts.connect(next).acceptOwnership(f));
  ({ owner, serverKey } = await roles());
  if (!same(owner, next.address) || !same(serverKey, next.address)) stop("the payout contract does not have the new wallet everywhere. Run this again.");
}
console.log(`\nThe new wallet holds ${usdcText(await usdc.balanceOf(next.address))} and ${polText(await provider.getBalance(next.address))}.`);
if (process.env.DECLOUD_BLOCK_FILE) (await import("node:fs")).writeFileSync(process.env.DECLOUD_BLOCK_FILE, `${from}\n`);
