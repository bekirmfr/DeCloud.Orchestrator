// A node of a throwaway owner, as far as signing in goes: what `decloud register` and the
// agent's heartbeat do on a real one.
//   node.mjs register    registers (again) and keeps the login
//   node.mjs heartbeat   calls with the login it has
//   node.mjs old         calls with the login from before the last register
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { randomBytes } from "node:crypto";

const { ethers } = createRequire("/opt/decloud/publish/server/src/Orchestrator/wwwroot-next/package.json")("ethers");
const SERVER = "http://localhost:5050", FILE = "/root/test-node.json";
const node = existsSync(FILE) ? JSON.parse(readFileSync(FILE, "utf8"))
  : { key: ethers.Wallet.createRandom().privateKey, machine: randomBytes(16).toString("hex") };

if (process.argv[2] === "register") {
  const wallet = new ethers.Wallet(node.key);
  const { data: terms } = await (await fetch(`${SERVER}/api/tos`)).json();
  // Same text as cli/cli-decloud-node.
  const message = `DeCloud Node Declaration

Country:    ZZ
Region:     default
Machine ID: ${node.machine}
Wallet:     ${wallet.address}
Terms of Service version: ${terms.version}
Terms of Service hash: ${terms.hash}
Timestamp:  ${new Date().toISOString().slice(0, 19)}Z

This signature attests that the operator of this wallet declares
the above DeCloud node to be located in the stated country and
network region, and that the operator has read and accepts the
DeCloud Terms of Service identified above. The orchestrator will
use this declaration for jurisdictional placement of tenant
workloads.`;
  const answer = await (await fetch(`${SERVER}/api/nodes/register`, {
    method: "POST", headers: { "content-type": "application/json" },
    body: JSON.stringify({
      machineId: node.machine, name: "test-node", walletAddress: wallet.address, hardwareInventory: {},
      agentVersion: "installer-test", supportedImages: [], publicIp: "", country: "ZZ", region: "default",
      signature: await wallet.signMessage(message), message,
    }),
  })).json();
  if (!answer.data?.apiKey) { console.error(JSON.stringify(answer)); process.exit(1); }
  writeFileSync(FILE, JSON.stringify({ ...node, old: node.login, login: answer.data.apiKey }));
  console.log("registered");
} else {
  const login = process.argv[2] === "old" ? node.old : node.login;
  const { status } = await fetch(`${SERVER}/api/nodes/me`, { headers: { authorization: `Bearer ${login}` } });
  console.log(status === 200 ? "accepted" : status === 401 ? "refused" : `HTTP ${status}`);
}
