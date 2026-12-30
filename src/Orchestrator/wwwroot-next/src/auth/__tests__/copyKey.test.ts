import { describe, expect, it } from "vitest";
import { copyKeyOwner } from "../copyKey";

const bytes = (hex: string) => Uint8Array.from(hex.match(/../g)!, (b) => parseInt(b, 16));

// Made by CopyKeyLock.Lock of DeCloud.Shared, for the public key of "0xsignature", VM "vm-1" and
// the key 00 01 02 ... 1f. If this fails, owners can't open copies that nodes made before.
const LOCK = bytes(
  "0484edbed942fc56c79e1aca2cabb1fdf0422d4afc80eba3351e52616885f9b809c3fc85b780080692c03f77993826f3bbd1a0bbf1a1f495c43ec631faa6f04036d1f3f073840451d7742fba608ff450c9c3a36e57cebe21cc27ab8dff3c4461b32368ef07185d77df5a4970411a5cee0c",
);

describe("copyKeyOwner", () => {
  it("opens what a node locked", () => {
    expect(copyKeyOwner("0xsignature").open(LOCK, "vm-1")).toEqual(Uint8Array.from({ length: 32 }, (_, i) => i));
  });

  it("makes the same public key every time", () => {
    const key = Array.from(copyKeyOwner("0xsignature").publicKey, (b) => b.toString(16).padStart(2, "0")).join("");
    expect(key).toBe(
      "04aa890ffe71e3142e5a80186b23c3c15d6b833e6b13cdc9b7232096fe5362a66d9d702d5c7a5a2f66e39e1087552006d7d786ca492dd8e2b121c068e84a9309a3",
    );
  });

  it("doesn't open for another wallet or another VM", () => {
    expect(() => copyKeyOwner("0xother").open(LOCK, "vm-1")).toThrow();
    expect(() => copyKeyOwner("0xsignature").open(LOCK, "vm-2")).toThrow();
  });
});
