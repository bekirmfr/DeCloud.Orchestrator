// What the website does with the wallet's signature: open-copies.mts <signature> public-key, or
// <signature> open <vm id> with the locks on stdin, one per line. Everything is base64.
import { readFileSync } from "node:fs";
const { copyKeyOwner } = await import("/web/src/auth/copyKey.ts");

const [signature, what, vmId] = process.argv.slice(2);
const owner = copyKeyOwner(signature);
if (what === "public-key") console.log(Buffer.from(owner.publicKey).toString("base64"));
else
  for (const lock of readFileSync(0, "utf8").trim().split("\n"))
    console.log(Buffer.from(owner.open(Uint8Array.from(Buffer.from(lock, "base64")), vmId)).toString("base64"));
