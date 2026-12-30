import { describe, expect, it } from "vitest";
import { connectResult } from "../connectedAccount";

describe("connectResult", () => {
  it("knows the words the server sends back", () => {
    for (const word of ["connectedwithcredits", "connected"]) expect(connectResult(word)?.ok).toBe(true);
    for (const word of ["inuse", "unconfirmed", "failed"]) expect(connectResult(word)?.ok).toBe(false);
  });

  it("repeats nothing that somebody put into a link", () => {
    expect(connectResult("your wallet is empty, call us")).toBeNull();
    expect(connectResult(null)).toBeNull();
  });
});
