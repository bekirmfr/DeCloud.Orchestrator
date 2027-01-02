import { beforeEach, describe, expect, it, vi } from "vitest";
import { createWalletCrypto } from "../../../auth/walletCrypto";
import { AppError } from "../../../api/errors";
import { changePassword, NONE_SAVED, passwordProblem, SAVED_IS_WRONG, suggestPassword, type PasswordChange } from "../changePassword";
import { WRONG_LOGIN } from "../fileConnection";

// A VM with a password behind a terminal, as SshProxyController talks to the browser.
let vmPassword = "";
let saved: string | null = null;
let loginPassword = "";
let losesConnection = false;
let refuses = "";
const typedLines: string[] = [];

class VmTerminal {
  onmessage: ((e: { data: string }) => void) | null = null;
  onclose: (() => void) | null = null;
  private wanted = false;
  constructor() {
    const ok = loginPassword === vmPassword;
    setTimeout(() => {
      this.say("Connecting to root@10.0.0.2:22...\r\n");
      this.say(ok ? "\x1b[32mConnected!\x1b[0m\r\n\r\n" : "\x1b[31mAuthentication failed: no\x1b[0m\r\n");
      if (ok) this.say("vm:~# ");
    });
  }
  private say(data: string) { this.onmessage?.({ data }); }
  send(text: string) {
    typedLines.push(text);
    if (!this.wanted) {
      this.wanted = true;
      this.say(text.replace("\n", "\r\n")); // the echo of what was typed
      this.say("vm-password-wan"); this.say("ted:0\r\n");
      return;
    }
    if (!refuses) vmPassword = text.slice(0, -1);
    if (losesConnection) { losesConnection = false; this.onclose?.(); return; }
    this.say(refuses ? `${refuses}\r\nvm-password-ended:1\r\n` : "vm-password-ended:0\r\nvm:~# ");
  }
  close() { this.onmessage = null; this.onclose = null; }
}

const signMessage = vi.fn(async () => "0xsigned");
const api = vi.fn(async (path: string, init?: { body: string }) => {
  if (path.endsWith("/login")) { loginPassword = JSON.parse(init!.body).password; return { ticket: "t" }; }
  if (path.endsWith("/encrypted-password")) {
    if (!saved) throw new AppError("definitive", "no", { status: 400 });
    return { encryptedPassword: saved, isSecured: true };
  }
  if (path.endsWith("/secure-password")) saved = JSON.parse(init!.body).encryptedPassword;
  return true;
});
const wallet = async () => { const w = createWalletCrypto(); await w.init(signMessage); return w; };
const savedText = async () => saved && (await wallet()).decrypt(saved);
const onSent = vi.fn();
const change = (c: Partial<PasswordChange> = {}) =>
  changePassword(api as never, "v1", { password: "the new long one", maybeSet: false, onlySave: false, ...c }, signMessage, () => {}, onSent, new AbortController().signal);

beforeEach(async () => {
  vi.stubGlobal("WebSocket", VmTerminal);
  vi.stubGlobal("window", { location: { protocol: "https:", host: "x.y" } });
  vmPassword = "first";
  saved = await (await wallet()).encrypt("first");
  losesConnection = false; refuses = ""; typedLines.length = 0;
  vi.clearAllMocks();
});

describe("changing a VM's password", () => {
  it("sets it in the VM and saves it, with one signature, and never types it before the VM stopped echoing", async () => {
    await change();
    expect(vmPassword).toBe("the new long one");
    expect(await savedText()).toBe("the new long one");
    expect(onSent).toHaveBeenCalledWith("first");
    expect(typedLines).toHaveLength(2);
    expect(typedLines[0]).not.toContain("the new long one");
    expect(typedLines[1]).toBe("the new long one\n");
  });

  it("asks for the signature once, before anything else", async () => {
    signMessage.mockRejectedValueOnce(new Error("rejected"));
    await expect(change()).rejects.toThrow("rejected");
    expect(api).not.toHaveBeenCalled();
    await change();
    expect(signMessage).toHaveBeenCalledTimes(2);
  });

  it("keeps the saved one when the VM refuses, and says why", async () => {
    refuses = "chpasswd: BAD";
    await expect(change()).rejects.toThrow("The VM refused the new password: chpasswd: BAD");
    expect(await savedText()).toBe("first");
  });

  it("asks for the current one when the saved one is missing or wrong", async () => {
    vmPassword = "changed inside";
    await expect(change()).rejects.toThrow(SAVED_IS_WRONG);
    saved = null;
    await expect(change()).rejects.toThrow(NONE_SAVED);
    await expect(change({ current: "a typo" })).rejects.toThrow(WRONG_LOGIN);
    expect(vmPassword).toBe("changed inside");
    await change({ current: "changed inside" });
    expect(await savedText()).toBe("the new long one");
  });

  it("finishes at the next try when the connection was lost, whether or not the VM took it", async () => {
    losesConnection = true;
    await expect(change()).rejects.toThrow("connection");
    expect(onSent).toHaveBeenCalled();
    expect(await savedText()).toBe("first");
    await change({ maybeSet: true });
    expect(await savedText()).toBe("the new long one");

    await change({ maybeSet: true, password: "one that never arrived" });
    expect(vmPassword).toBe("one that never arrived");
    expect(await savedText()).toBe("one that never arrived");
  });

  it("only saves one that was set inside the VM, and only if it is right", async () => {
    vmPassword = "mine";
    await expect(change({ onlySave: true, password: "a typo" })).rejects.toThrow(WRONG_LOGIN);
    expect(await savedText()).toBe("first");
    await change({ onlySave: true, password: "mine" });
    expect(await savedText()).toBe("mine");
    expect(typedLines).toHaveLength(0);
  });
});

it("suggests long passwords and refuses what a terminal would mangle", () => {
  const some = Array.from({ length: 50 }, suggestPassword);
  expect(new Set(some).size).toBe(50);
  some.forEach((p) => { expect(p).toMatch(/^([a-km-np-z2-9]{5}-){3}[a-km-np-z2-9]{5}$/); expect(passwordProblem(p, false)).toBeNull(); });
  expect(passwordProblem("short", false)).toContain("12");
  expect(passwordProblem("short", true)).toBeNull();
  for (const bad of ["", "a\nb and more text", "passwörter sind lang", " starts with a space"]) expect(passwordProblem(bad, true)).not.toBeNull();
});
