import { describe, expect, it } from "vitest";
import { webAddresses } from "../webAddresses";

describe("webAddresses", () => {
  it("lists the VM's own domains before the given one", () => {
    expect(webAddresses({
      defaultSubdomain: "a-1.vms.example", defaultSubdomainEnabled: true,
      customDomains: [{ domain: "shop.example", status: "Active" }, { domain: "new.example", status: "PendingDns" }, { domain: "bad.example", status: "Error" }],
    })).toEqual([{ host: "shop.example" }, { host: "new.example", pending: true }, { host: "bad.example", pending: true }, { host: "a-1.vms.example" }]);
  });
  it("counts the domains of a stopped VM as set up", () => {
    expect(webAddresses({ customDomains: [{ domain: "shop.example", status: "Paused" }] })).toEqual([{ host: "shop.example" }]);
  });
  it("leaves out an address that is turned off or not there yet", () => {
    expect(webAddresses({ defaultSubdomain: "a-1.vms.example", defaultSubdomainEnabled: false })).toEqual([]);
    expect(webAddresses({ defaultSubdomain: null, defaultSubdomainEnabled: true })).toEqual([]);
    expect(webAddresses(null)).toEqual([]);
  });
});
