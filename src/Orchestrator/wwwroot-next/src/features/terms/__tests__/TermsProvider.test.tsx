import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { TermsProvider } from "../TermsProvider";
import { useRequireTerms, type RequireTerms } from "../useTerms";

const h = vi.hoisted(() => ({ api: vi.fn(), signMessage: vi.fn() }));
vi.mock("../../../auth/AuthProvider", () => ({
  useAuth: () => ({
    api: h.api,
    getSigner: async () => ({ getAddress: async () => "0xAbC", signMessage: h.signMessage }),
  }),
}));
(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;

let root: Root;
let requireTerms: RequireTerms;
let accepted: boolean;

function Probe() {
  requireTerms = useRequireTerms();
  return null;
}

const button = (label: string) =>
  [...document.querySelectorAll("button")].find((b) => b.textContent === label)!;
const click = (label: string) => act(async () => { button(label).click(); });
const dialog = () => document.querySelector('[role="dialog"]');

/** Start an action's terms check; returns how it settles. */
async function start() {
  const outcome = vi.fn();
  await act(async () => {
    requireTerms().then(() => outcome("ok"), (e: Error) => outcome(e.message));
  });
  return outcome;
}

beforeEach(async () => {
  accepted = false;
  h.signMessage.mockReset().mockResolvedValue("0xsig");
  h.api.mockReset().mockImplementation(async (path: string) => {
    if (path === "/api/tos/status") return { version: "v1", hash: "h", accepted };
    if (path === "/api/tos") return { version: "v1", hash: "h", text: "Be nice." };
    if (path === "/api/tos/accept") { accepted = true; return {}; }
    throw new Error(`unexpected ${path}`);
  });
  const el = document.body.appendChild(document.createElement("div"));
  root = createRoot(el);
  await act(async () => root.render(<TermsProvider><Probe /></TermsProvider>));
});
afterEach(async () => {
  await act(async () => root.unmount());
  document.body.innerHTML = "";
});

describe("TermsProvider", () => {
  it("lets the action through without asking when the terms are already accepted", async () => {
    accepted = true;
    expect(await start()).toHaveBeenCalledWith("ok");
    expect(dialog()).toBeNull();
  });

  it("shows the terms, and continues only after they are signed", async () => {
    const outcome = await start();
    expect(dialog()?.textContent).toContain("Be nice.");
    expect(outcome).not.toHaveBeenCalled();
    await click("Accept and sign");
    expect(outcome).toHaveBeenCalledWith("ok");
    expect(dialog()).toBeNull();
  });

  it("stops the action when the user declines, and asks again next time", async () => {
    const outcome = await start();
    await click("Decline");
    expect(outcome).toHaveBeenCalledWith("You need to accept the Terms of Service to continue.");
    await start();
    expect(dialog()).not.toBeNull();
  });

  it("stays open with an explanation when the wallet rejects the signature", async () => {
    h.signMessage.mockRejectedValueOnce({ code: "ACTION_REJECTED" });
    const outcome = await start();
    await click("Accept and sign");
    expect(document.querySelector('[role="alert"]')?.textContent).toBe("You didn't sign, so nothing was changed.");
    expect(outcome).not.toHaveBeenCalled();
  });

  it("shares one prompt between actions started together", async () => {
    const first = await start();
    const second = await start();
    expect(document.querySelectorAll('[role="dialog"]')).toHaveLength(1);
    await click("Accept and sign");
    expect(first).toHaveBeenCalledWith("ok");
    expect(second).toHaveBeenCalledWith("ok");
  });
});
