import { describe, it, expect } from "vitest";
import { canMigrate, diskStages, isSwitchingOver, moveStages, vmBadge, whatHappens, type VmMove } from "../migration";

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
  it("shows a VM that only gets a new size without any copying", () => {
    expect(vmBadge({ status: "Stopped", move: move("Starting", { staysOnNode: true }) }).label).toBe("Changing size");
    expect(moveStages(move("Stopping", { staysOnNode: true })).map((s) => s.state)).toEqual(["now", "next"]);
    expect(moveStages(move("Starting", { staysOnNode: true })).map((s) => s.state)).toEqual(["done", "now"]);
  });
  it("says before whether the VM will be off", () => {
    expect(whatHappens(true, false, true).join(" ")).toContain("keeps running where it is");
    expect(whatHappens(true, true, true).join(" ")).toContain("shut down");
    expect(whatHappens(false, true, true).join(" ")).toContain("with its new size");
  });
  it("shows one stage at a time, with the blocks of the copy under way", () => {
    const states = (m: VmMove) => moveStages(m).map((s) => s.state);
    expect(states(move("Copying"))).toEqual(["now", "next", "next"]);
    expect(states(move("Ready", { waitForOwner: true }))).toEqual(["done", "next", "next"]);
    expect(states(move("LastCopy"))).toEqual(["done", "now", "next"]);
    expect(states(move("Starting"))).toEqual(["done", "done", "now"]);
    const [copy] = moveStages(move("Copying", { blocksThere: 1999, blocksTotal: 2000 }));
    expect(copy).toMatchObject({ percent: 99, detail: "Your VM keeps running. 1,999 of 2,000 blocks · measuring the speed…" });
    expect(moveStages(move("Copying"))[0]!.percent).toBeUndefined();
  });
  it("shows the speed and the time left of a copy under way", () => {
    const detail = (step: "Copying" | "LastCopy", blocksThere: number, blocksPerMinute: number) =>
      moveStages(move(step, { blocksThere, blocksTotal: 2225, blocksPerMinute }))[step === "Copying" ? 0 : 1]!.detail;
    expect(detail("Copying", 141, 13.2)).toBe("Your VM keeps running. 141 of 2,225 blocks · 13 blocks/min · about 2.6 h left");
    expect(detail("LastCopy", 2200, 13.2)).toBe("The VM is off. 2,200 of 2,225 blocks · 13 blocks/min · about 2 min left");
    expect(detail("Copying", 141, 0.2)).toBe("Your VM keeps running. 141 of 2,225 blocks · almost nothing copied lately");
    expect(detail("LastCopy", 2225, 13.2)).toBe("The VM is off. 2,225 of 2,225 blocks");
  });
  it("shows how much of a new VM's disk is there until it starts", () => {
    const disk = (blocksThere: number, more = {}) =>
      diskStages({ status: "Provisioning", diskBuild: { blocksThere, blocksTotal: 202, blocksPerMinute: 20 }, ...more });
    expect(disk(102)![0]).toEqual({
      label: "Get the disk from its copy", state: "now", percent: 50, detail: "102 of 202 blocks · 20 blocks/min · about 5 min left",
    });
    expect(disk(0, { fromSnapshot: { snapshotId: "s", vmId: "v" } })![0]!.label).toBe("Get the disk from the snapshot");
    expect(disk(202)!.map((s) => s.state)).toEqual(["done", "now"]);
    expect(disk(102, { status: "Running" })).toBeNull();
    expect(disk(102, { move: move("Starting") })).toBeNull(); // the migration says it
    expect(disk(102, { diskBuild: null })).toBeNull();         // from an image, or an older node
  });
});
