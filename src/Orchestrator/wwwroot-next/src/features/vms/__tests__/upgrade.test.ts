import { describe, expect, it } from "vitest";
import { canMigrate, vmBadge } from "../migration";
import { upgradeStages, type VmUpgrade } from "../upgrade";
import { canExport } from "../vmExport";
import type { VmDetail } from "../useVms";

const states = (upgrade: VmUpgrade) => upgradeStages(upgrade).map((s) => s.state);

describe("upgrading a VM", () => {
  it("shows what is done and what comes next", () => {
    expect(states({ toVersion: "2", stage: "Snapshot" })).toEqual(["now", "next", "next", "next"]);
    expect(states({ toVersion: "2", stage: "Checking" })).toEqual(["done", "done", "done", "now"]);
  });

  it("names the version whose step is running", () => {
    expect(upgradeStages({ toVersion: "3", stage: "Scripts", report: { version: "2" } })[1]!.detail).toBe("The step to version 2 is running.");
  });

  it("offers nothing else meanwhile", () => {
    const vm = { status: "Running", complianceHold: false, spec: {}, upgrade: { toVersion: "2", stage: "Scripts" } } as VmDetail;
    expect(vmBadge(vm).label).toBe("Upgrading");
    expect(canMigrate(vm) || canExport(vm)).toBe(false);
    expect(vmBadge({ ...vm, upgrade: { toVersion: "2", stage: "GoingBack" } }).label).toBe("Going back");
  });
});
