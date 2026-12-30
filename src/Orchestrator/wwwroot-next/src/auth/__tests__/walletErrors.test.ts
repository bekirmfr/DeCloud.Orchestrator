import { describe, it, expect } from "vitest";
import { makeError } from "ethers";
import { classifyWalletError } from "../../api/errors";

// What people read when their wallet doesn't sign. Ethers puts the whole request into its messages.
describe("classifyWalletError", () => {
  it("says in plain words that nothing happened when the wallet was closed", () => {
    const closed = makeError("user rejected action", "ACTION_REJECTED", { action: "signMessage", reason: "rejected", info: { payload: { method: "personal_sign" } } });
    expect(closed.message).toContain("personal_sign");
    for (const e of [closed, { code: 4001, message: "User rejected the request." }])
      expect(classifyWalletError(e)).toMatchObject({ kind: "cancel", message: "You didn't sign, so nothing was changed." });
  });

  it("keeps the request out of other messages too", () => {
    const failed = makeError("wallet is locked", "UNKNOWN_ERROR", { info: { payload: { method: "personal_sign" } } } as never);
    expect(classifyWalletError(failed)).toMatchObject({ kind: "definitive", message: "wallet is locked" });
  });
});
