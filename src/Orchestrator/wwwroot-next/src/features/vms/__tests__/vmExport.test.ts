import { describe, it, expect } from "vitest";
import { canExport, convertCommand, resumeCommand } from "../vmExport";

const vm = (extra: object) => ({
  status: 3, complianceHold: false, move: null,
  spec: { virtualCpuCores: 1, memoryBytes: 1, diskBytes: 1, replicationFactor: 0 },
  ...extra,
});

describe("canExport", () => {
  it("offers it for a VM that runs or is stopped", () => {
    expect(canExport(vm({}))).toBe(true);
    expect(canExport(vm({ status: 7 }))).toBe(true);
    expect(canExport(vm({ status: 6 }))).toBe(false);
  });

  it("does not offer it for a held VM, one that is migrated, or a container", () => {
    expect(canExport(vm({ complianceHold: true }))).toBe(false);
    expect(canExport(vm({ move: { targetNodeName: "b", waitForOwner: false, step: "Copying" } }))).toBe(false);
    expect(canExport(vm({ spec: { ...vm({}).spec, deploymentMode: "Container" } }))).toBe(false);
  });
});

describe("commands", () => {
  it("keep a name in one piece, whatever is in it", () => {
    expect(convertCommand("my vm", "vdi")).toBe("qemu-img convert -O vdi 'my vm.qcow2' 'my vm.vdi'");
    expect(resumeCommand("it's; rm -rf ~", "https://x/y?key=1")).toBe(`curl -C - -o 'it'\\''s; rm -rf ~.qcow2' 'https://x/y?key=1'`);
  });
});
