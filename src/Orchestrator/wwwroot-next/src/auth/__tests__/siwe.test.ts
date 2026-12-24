import { describe, it, expect } from "vitest";
import { createDecloudSiweConfig } from "../siwe";

const ADDRESS = "0x19E7E376E7C213B7E7e7e46cc70A5dD086DAff2A";

describe("sign-in message", () => {
  it("names the server's chain, not the wallet's", () => {
    const config = createDecloudSiweConfig({
      orchestratorUrl: "",
      chainId: 80002,
      onAuthenticated: () => {},
      getCurrentSession: async () => null,
    });
    // What AppKit passes for a wallet that is on Ethereum (chain 1).
    const message = config.createMessage({
      address: `did:pkh:eip155:1:${ADDRESS}`,
      chainId: 1,
      domain: "decloud.test",
      uri: "https://decloud.test",
      version: "1",
      nonce: "abcdefgh12345678",
      iat: "2026-12-24T09:00:00.000Z",
    });
    expect(message).toContain("Chain ID: 80002");
    expect(message.split("\n")[1]).toBe(ADDRESS);
  });
});
