import { describe, it, expect } from "vitest";
import { advice, canCheck, checkCommand, diskText, memoryText, processorText, type VmCheck } from "../vmCheck";

const GB = 1024 ** 3;
const good: VmCheck = {
  checkedAt: "2026-12-30T00:00:00Z", nodeId: "n", processorPercent: 340, processorLow: false,
  memoryBytes: 1.9 * GB, memoryTestedBytes: 1.5 * GB, memoryBytesPerSecond: 6 * GB, memoryDifferent: false, memoryLow: false, rentedMemoryBytes: 2 * GB,
  diskBytes: 20 * GB, diskWriteBytesPerSecond: 200 * 1024 ** 2, diskReadBytesPerSecond: 400 * 1024 ** 2,
};
const vm = (extra: object) => ({
  status: 3, move: null, spec: { virtualCpuCores: 1, memoryBytes: 1, diskBytes: 1, replicationFactor: 0 }, ...extra,
});

describe("a check of a VM", () => {
  it("is offered for a running VM that stays where it is, not for a container", () => {
    expect(canCheck(vm({}))).toBe(true);
    expect(canCheck(vm({ status: 7 }))).toBe(false);
    expect(canCheck(vm({ move: { targetNodeName: "b", waitForOwner: false, step: "Copying" } }))).toBe(false);
    expect(canCheck(vm({ spec: { ...vm({}).spec, deploymentMode: "Container" } }))).toBe(false);
  });

  it("is one line for the terminal", () => {
    expect(checkCommand("https://x.y", "ab12", "v1")).toBe("curl -fsSL https://x.y/vm-check.sh | sh -s https://x.y ab12 v1");
  });

  it("says what the VM got", () => {
    expect(processorText(good)).toBe("all you rent, or more");
    expect(memoryText(good)).toBe("1.9 GB of 2.0 GB, 1.5 GB tested at 6.0 GB/s");
    expect(diskText(good)).toBe("writes 200.0 MB/s, reads 400.0 MB/s");
    expect(memoryText({ ...good, memoryBytesPerSecond: null })).toBe("1.9 GB of 2.0 GB, too little free to test");
    expect(advice(good)).toBeNull();
  });

  it("says what to do when it is low", () => {
    const low = { ...good, processorPercent: 60, processorLow: true };
    expect(processorText(low)).toBe("60 % of what you rent");
    expect(advice(low)).toContain("less processor time than");
    expect(advice({ ...low, memoryLow: true })).toContain("less processor time and memory than");
    expect(advice({ ...good, memoryDifferent: true, memoryLow: true })).toContain("Move this VM");
  });
});
