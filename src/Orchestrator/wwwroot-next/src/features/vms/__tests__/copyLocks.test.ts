import { describe, expect, it, vi } from "vitest";
import type { Api } from "../../../api/client";
import { giveLock, openCopies } from "../copyLocks";

// Made by CopyKeyLock.cs for the VM "vm-1", as in auth/__tests__/copyKey.test.ts.
const LOCK = "BITtvtlC/FbHnhrKLKux/fBCLUr8gOujNR5SYWiF+bgJw/yFt4AIBpLAP3eZOCbzu9Ggu/Gh9JXEPsYx+qbwQDbR8/BzhARR13QvumCP9FDJw6NuV86+Icwnq43/PERhsyNo7wcYXXffWklwQRpc7gw=";
const KEY = btoa(String.fromCharCode(...Array.from({ length: 32 }, (_, i) => i)));

const sign = () => Promise.resolve("0xsignature");

describe("openCopies", () => {
  it("sends the opened key, and nothing else that came from the wallet", async () => {
    const api = vi.fn().mockResolvedValue(true);
    await openCopies(api as unknown as Api, { id: "vm-1" }, [LOCK], sign);
    expect(api.mock.calls).toEqual([["/api/vms/vm-1/copy-key", { method: "POST", body: JSON.stringify({ key: KEY }) }]]);
  });

  it("says so if it is another wallet, and sends nothing", async () => {
    const api = vi.fn();
    await expect(openCopies(api as unknown as Api, { id: "vm-1" }, [LOCK], () => Promise.resolve("0xother"))).rejects.toThrow(/wallet can't open/);
    expect(api).not.toHaveBeenCalled();
  });
});

describe("giveLock", () => {
  it("sends the public half only", async () => {
    const api = vi.fn().mockResolvedValue(true);
    await giveLock(api as unknown as Api, "0xsignature");
    const body = api.mock.calls[0]?.[1].body as string;
    const { publicKey } = JSON.parse(body) as { publicKey: string };
    expect(atob(publicKey)).toHaveLength(65);
    expect(body).not.toContain("0xsignature");
  });
});
