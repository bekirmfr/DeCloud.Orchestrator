import { describe, it, expect } from "vitest";
import type { Api } from "../../../api/client";
import { definitive, uncertain } from "../../../api/errors";
import { revealPassword } from "../walletPassword";

const reveal = (error: unknown) =>
  revealPassword((() => Promise.reject(error)) as unknown as Api, "vm", () => Promise.resolve("0x"));

describe("revealPassword", () => {
  it("says no password was saved only when the server says so", async () => {
    await expect(reveal(definitive("Failed to fetch encrypted password", 400))).rejects.toThrow("No saved password");
  });
  it("doesn't blame a missing password for a network or server error", async () => {
    await expect(reveal(uncertain("Network request failed"))).rejects.toThrow("from the server");
    await expect(reveal(definitive("Request failed (500)", 500))).rejects.toThrow("from the server");
  });
});
