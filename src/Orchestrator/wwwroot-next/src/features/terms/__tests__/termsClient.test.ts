// @vitest-environment node
// (ethers rejects jsdom's Buffer, which belongs to another realm.)
import { describe, it, expect, vi } from "vitest";
import { Wallet, verifyMessage } from "ethers";
import { acceptTerms, buildAcceptanceMessage, type TermsDocument } from "../termsClient";
import type { Api } from "../../../api/client";

const doc: TermsDocument = { version: "2026-06-26", hash: "ab12", text: "# Terms" };

describe("buildAcceptanceMessage", () => {
  it("is byte-for-byte what TosService.BuildAcceptanceMessage rebuilds", () => {
    expect(buildAcceptanceMessage("0xAbC", "v1", "ff00", 1700000000)).toBe(
      "DeCloud Terms of Service Acceptance\nWallet: 0xAbC\nVersion: v1\nHash: ff00\nTimestamp: 1700000000"
    );
  });
});

describe("acceptTerms", () => {
  it("posts a signature that recovers to the wallet, over the terms that were shown", async () => {
    const wallet = Wallet.createRandom();
    const api = vi.fn().mockResolvedValue({});
    await acceptTerms(api as unknown as Api, wallet, doc);

    const [path, options] = api.mock.calls[0]!;
    expect(path).toBe("/api/tos/accept");
    const body = JSON.parse(options.body);
    expect(body).toMatchObject({ version: doc.version, hash: doc.hash });
    const message = buildAcceptanceMessage(wallet.address, doc.version, doc.hash, body.timestamp);
    expect(verifyMessage(message, body.signature)).toBe(wallet.address);
  });

  it("treats a rejected signature as a cancel and sends nothing", async () => {
    const api = vi.fn();
    const signer = {
      getAddress: async () => "0xAbC",
      signMessage: async () => { throw { code: "ACTION_REJECTED" }; },
    };
    await expect(acceptTerms(api as unknown as Api, signer, doc)).rejects.toMatchObject({ kind: "cancel" });
    expect(api).not.toHaveBeenCalled();
  });
});
