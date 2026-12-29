import { describe, expect, it } from "vitest";
import { keyComment, keyProblem } from "../sshKeys";

const KEY = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoL anna@laptop";

describe("keyProblem", () => {
  it("takes public keys, also with an empty line behind them", () => {
    expect(keyProblem(KEY + "\n")).toBeNull();
    expect(keyProblem("sk-ssh-ed25519@openssh.com AAAA")).toBeNull();
    expect(keyProblem("ecdsa-sha2-nistp256 AAAA")).toBeNull();
  });
  it("never lets a private key through", () => {
    expect(keyProblem("-----BEGIN OPENSSH PRIVATE KEY-----\nb3Bl\n-----END OPENSSH PRIVATE KEY-----")).toMatch(/private key/);
  });
  it("refuses two keys and other text", () => {
    expect(keyProblem(`${KEY}\n${KEY}`)).toMatch(/one line/);
    expect(keyProblem("ssh-ed25519")).not.toBeNull();
    expect(keyProblem("hello world")).not.toBeNull();
  });
});

it("keyComment is the text behind the key", () => {
  expect(keyComment(KEY)).toBe("anna@laptop");
  expect(keyComment("ssh-ed25519 AAAA")).toBe("");
});
