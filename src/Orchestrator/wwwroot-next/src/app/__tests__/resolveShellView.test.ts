import { describe, it, expect } from "vitest";
import { resolveShellView } from "../resolveShellView";

describe("resolveShellView — status → surface (DESIGN §4/§5)", () => {
  it("NEEDS_CONNECT → connect gate", () => {
    expect(resolveShellView("NEEDS_CONNECT")).toEqual({ surface: "connect" });
  });

  it("NEEDS_AUTH → reauth gate (sign in)", () => {
    expect(resolveShellView("NEEDS_AUTH")).toEqual({ surface: "reauth", reason: "auth" });
  });

  it("ADDRESS_MISMATCH → reauth gate, reason=address-mismatch (fail closed)", () => {
    expect(resolveShellView("ADDRESS_MISMATCH")).toEqual({ surface: "reauth", reason: "address-mismatch" });
  });

  it("WRONG_NETWORK → app shown, network banner, payments BLOCKED", () => {
    expect(resolveShellView("WRONG_NETWORK")).toEqual({ surface: "app", banner: "wrong-network", paymentsBlocked: true });
  });

  it("UNCERTAIN → app shown with last-known, stale banner, NOT blocked", () => {
    expect(resolveShellView("UNCERTAIN")).toEqual({ surface: "app", banner: "stale", paymentsBlocked: false });
  });

  it("READY → app, no banner, nothing blocked", () => {
    expect(resolveShellView("READY")).toEqual({ surface: "app", banner: "none", paymentsBlocked: false });
  });

  it("only WRONG_NETWORK blocks payments", () => {
    const blocked = (["READY", "UNCERTAIN", "WRONG_NETWORK"] as const).filter((s) => {
      const v = resolveShellView(s);
      return v.surface === "app" && v.paymentsBlocked;
    });
    expect(blocked).toEqual(["WRONG_NETWORK"]);
  });
});
