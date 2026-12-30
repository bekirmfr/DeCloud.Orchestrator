import { beforeEach, describe, expect, it, vi } from "vitest";
import { definitive, uncertain } from "../../../api/errors";
import { rememberInvite, tellInvite } from "../invite";
import { postUrl } from "../useEarn";

const CODE = "abcdefgh23";
const come = (query: string) => { window.history.replaceState(null, "", `/app/${query}`); rememberInvite(); };

describe("a friend's link", () => {
  beforeEach(() => localStorage.clear());

  it("keeps the code, takes it out of the address and tells it once", async () => {
    come(`?invite=${CODE}&x=1`);
    expect(window.location.search).toBe("?x=1");
    const api = vi.fn().mockResolvedValue(true);
    expect(await tellInvite(api as never)).toBe(true);
    expect(api).toHaveBeenCalledWith("/api/earn/invited", { method: "POST", body: JSON.stringify({ code: CODE }) });
    await tellInvite(api as never);
    expect(api).toHaveBeenCalledTimes(1);
  });

  it("ignores anything that is no code", async () => {
    come("?invite=<script>");
    const api = vi.fn();
    expect(await tellInvite(api as never)).toBe(false);
    expect(api).not.toHaveBeenCalled();
  });

  it("tries again after a lost connection, but not after a refusal", async () => {
    come(`?invite=${CODE}`);
    const api = vi.fn().mockRejectedValueOnce(uncertain()).mockRejectedValueOnce(definitive("no", 400));
    await tellInvite(api as never);
    await tellInvite(api as never);
    await tellInvite(api as never);
    expect(api).toHaveBeenCalledTimes(2);
  });
});

it("the post holds the customer's link and says that it is advertising", () => {
  const text = new URL(postUrl("https://decloud.example/i/abc")).searchParams.get("text");
  expect(text).toContain("#ad");
  expect(text).toContain("https://decloud.example/i/abc");
});
