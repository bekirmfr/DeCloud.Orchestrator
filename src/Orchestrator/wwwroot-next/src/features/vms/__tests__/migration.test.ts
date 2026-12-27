import { describe, it, expect } from "vitest";
import { canMigrate, isSwitchingOver, moveStages, vmBadge, type VmMove } from "../migration";

const move = (step: VmMove["step"], more: Partial<VmMove> = {}): VmMove => ({ targetNodeName: "b", waitForOwner: false, step, ...more });
const vm = { status: "Running", complianceHold: false, move: null, spec: { virtualCpuCores: 1, memoryBytes: 1, diskBytes: 1 } } as const;

describe("migration", () => {
  it("is offered for a running VM that is not on its way already", () => {
    expect(canMigrate(vm)).toBe(true);
    expect(canMigrate({ ...vm, status: "Stopped" })).toBe(false);
    expect(canMigrate({ ...vm, move: move("Copying") })).toBe(false);
    expect(canMigrate({ ...vm, spec: { ...vm.spec, deploymentMode: 1 } })).toBe(false);
  });
  it("says that the VM is off only once it is shut down", () => {
    expect(["Copying", "Ready", "Stopping", "LastCopy", "Starting"].map((s) => isSwitchingOver(move(s as VmMove["step"]))))
      .toEqual([false, false, true, true, true]);
  });
  it("is what the badge says while the VM changes nodes, whatever its nodes make of it", () => {
    expect(vmBadge({ status: "Running", move: move("Copying") }).label).toBe("Running");
    expect(vmBadge({ status: "Stopped", move: move("LastCopy") }).label).toBe("Migrating");
    expect(vmBadge({ status: "Provisioning", move: move("Starting") }).label).toBe("Migrating");
    expect(vmBadge({ status: "Stopped", move: null }).label).toBe("Stopped");
  });
  it("shows one stage at a time, with the blocks of the copy under way", () => {
    const states = (m: VmMove) => moveStages(m).map((s) => s.state);
    expect(states(move("Copying"))).toEqual(["now", "next", "next"]);
    expect(states(move("Ready", { waitForOwner: true }))).toEqual(["done", "next", "next"]);
    expect(states(move("LastCopy"))).toEqual(["done", "now", "next"]);
    expect(states(move("Starting"))).toEqual(["done", "done", "now"]);
    const [copy] = moveStages(move("Copying", { blocksThere: 1999, blocksTotal: 2000 }));
    expect(copy).toMatchObject({ percent: 99, detail: "Your VM keeps running. 1,999 of 2,000 blocks." });
    expect(moveStages(move("Copying"))[0]!.percent).toBeUndefined();
  });
});
