import { afterEach, describe, expect, it, vi } from "vitest";
import { refreshOnce } from "../refreshOnce";
import { tokenStore } from "../tokenStore";

afterEach(() => {
  vi.unstubAllGlobals();
  tokenStore.clear();
});

describe("refreshOnce", () => {
  it("shares one refresh between callers that overlap, then allows the next", async () => {
    let finish!: (v: string) => void;
    const run = vi.fn(() => new Promise<string>((r) => { finish = r; }));
    const refresh = refreshOnce(run);

    const both = Promise.all([refresh(), refresh()]);
    await vi.waitFor(() => expect(run).toHaveBeenCalledTimes(1));
    finish("a");
    expect(await both).toEqual(["a", "a"]);

    const next = refresh();
    await vi.waitFor(() => expect(run).toHaveBeenCalledTimes(2));
    finish("b");
    expect(await next).toBe("b");
  });

  it("is not stuck after a refresh that threw", async () => {
    const run = vi.fn().mockRejectedValueOnce(new Error("net")).mockResolvedValueOnce("ok");
    const refresh = refreshOnce(run);
    await expect(refresh()).rejects.toThrow("net");
    expect(await refresh()).toBe("ok");
  });

  it("runs inside the lock that all tabs share", async () => {
    const request = vi.fn((_name: string, run: () => Promise<string>) => run());
    vi.stubGlobal("navigator", { locks: { request } });
    expect(await refreshOnce(async () => "ok")()).toBe("ok");
    expect(request).toHaveBeenCalledWith("dc-refresh", expect.any(Function));
  });
});

describe("tokenStore.isExpired", () => {
  const token = (secondsLeft: number) =>
    `h.${btoa(JSON.stringify({ exp: Math.floor(Date.now() / 1000) + secondsLeft }))}.s`;

  it.each([[-60, true], [10, true], [600, false]])("%i seconds left → %s", (left, expected) => {
    tokenStore.set(token(left));
    expect(tokenStore.isExpired()).toBe(expected);
  });

  it("is false without a readable token", () => {
    expect(tokenStore.isExpired()).toBe(false);
    tokenStore.set("garbage");
    expect(tokenStore.isExpired()).toBe(false);
  });
});
