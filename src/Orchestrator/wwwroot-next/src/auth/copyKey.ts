import { gcm } from "@noble/ciphers/aes.js";
import { p256 } from "@noble/curves/nist.js";
import { hkdf } from "@noble/hashes/hkdf.js";
import { sha256 } from "@noble/hashes/sha2.js";

// The copies of a VM on other nodes are encrypted with a key of the VM. Its node locks that
// key for the VM's owner, with the public half of a key pair made from the signature that the
// wallet already gives for the VM's password (ENCRYPTION_MESSAGE in walletCrypto.ts). The other
// half never leaves the browser. Must stay in step with CopyKeyLock.cs in DeCloud.Shared.

const POINT = 65;
const LOCK = POINT + 32 + 16;
const utf8 = (text: string) => new TextEncoder().encode(text);

export interface CopyKeyOwner {
  /** What nodes lock keys with. Not a secret. */
  publicKey: Uint8Array;
  /** Throws if the lock is for another wallet or another VM. */
  open(lock: Uint8Array, vmId: string): Uint8Array;
}

/** @param signature the wallet's signature of ENCRYPTION_MESSAGE */
export function copyKeyOwner(signature: string): CopyKeyOwner {
  const secret = p256.utils.randomSecretKey(hkdf(sha256, utf8(signature), undefined, utf8("decloud copy lock v1"), 48));
  return {
    publicKey: p256.getPublicKey(secret, false),
    open(lock, vmId) {
      if (lock.length !== LOCK) throw new Error("Not the lock of a copy key");
      const point = lock.slice(0, POINT);
      const shared = p256.getSharedSecret(secret, point).slice(1); // x only
      const wrap = hkdf(sha256, shared, point, utf8(`decloud copy key v1|${vmId}`), 32);
      return gcm(wrap, new Uint8Array(12)).decrypt(lock.slice(POINT));
    },
  };
}
