import { describe, expect, it } from "vitest";
import { sshCommand, type PortMappingInfo } from "../useDirectAccess";

const mapping = (vmPort: number, publicPort: number): PortMappingInfo =>
  ({ id: `${vmPort}`, vmPort, publicPort, protocol: 1, connectionExample: "" });
const info = (host: string, ...portMappings: PortMappingInfo[]) => ({ dnsName: "", portMappings, isDnsConfigured: false, host });

describe("sshCommand", () => {
  it("leads to the public address and port of the VM's SSH port", () => {
    expect(sshCommand(info("shop.direct.test", mapping(3306, 41000), mapping(22, 42157)))).toBe("ssh -p 42157 root@shop.direct.test");
  });
  it("is not there while SSH is closed or its public port is not known yet", () => {
    expect(sshCommand(info("shop.direct.test", mapping(3306, 41000)))).toBeNull();
    expect(sshCommand(info("shop.direct.test", mapping(22, 0)))).toBeNull();
    expect(sshCommand(info("", mapping(22, 42157)))).toBeNull();
  });
});
