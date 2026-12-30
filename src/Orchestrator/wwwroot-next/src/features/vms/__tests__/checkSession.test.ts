import { describe, expect, it } from "vitest";
import { CheckOutput } from "../checkSession";

const after = (...pieces: string[]) => {
  const output = new CheckOutput();
  pieces.forEach((p) => output.add(p));
  return output;
};
const login: [string, string] = ["Connecting to root@10.0.0.2:22...\r\n", "\x1b[32mConnected!\x1b[0m\r\n\r\n"];
const typed = 'vm:~# curl -fsSL https://x.y/vm-check.sh | sh -s https://x.y ab v1; echo "vm-check-ended:$?"\r\n';

describe("the hidden terminal of a check", () => {
  it("knows a refused login and when the shell is ready", () => {
    expect(after(login[0], "\x1b[31mAuthentication failed: no\x1b[0m\r\n").refused).toBe(true);
    expect(after(...login).refused).toBe(false);
    expect(after(...login).ready).toBe(false);
    expect(after(...login, "vm:~# ").ready).toBe(true);
  });

  it("follows the check to its end, also when the output is cut anywhere", () => {
    const output = after(...login, "vm:~# ", typed);
    expect(output.end).toBeNull(); // its own typing is no end
    output.add("Checking the proc");
    output.add("essor. This takes…\r\nChecking the memory...\r\n");
    expect(output.testing).toBe("memory");
    output.add("Done.\r\nvm-check-en");
    expect(output.end).toBeNull();
    output.add("ded:0\r\nvm:~# ");
    expect(output.end).toBe("");
  });

  it("says why it stopped", () => {
    expect(after(...login, "vm:~# ", typed, "\x1b[1mThe check stopped: no room\x1b[0m\r\nvm-check-ended:1\r\n").end)
      .toBe("The check stopped: no room");
  });
});
