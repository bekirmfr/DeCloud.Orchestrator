import { describe, expect, it } from "vitest";
import { activityBy, activityTone } from "../vmActivity";
import { vmBadge } from "../migration";
import { allowedActions } from "../vmStatus";

describe("a VM's log", () => {
  it("reads the level as a name or as a number", () => {
    expect([0, "Info", 1, "Warning", 2, "Error"].map(activityTone))
      .toEqual(["info", "info", "warning", "warning", "error", "error"]);
  });

  it("says who did it", () => {
    expect(activityBy("user", true)).toBe("You");
    expect(activityBy("user", false)).toBe("Owner");
    expect(activityBy("compliance", true)).toBe("Administrator");
    expect(activityBy("reconciler", true)).toBe("System");
  });
});

describe("a restart", () => {
  it("shows until it is finished, and can't be asked for twice", () => {
    expect(vmBadge({ status: 3, isRestarting: true })).toEqual({ label: "Restarting", tone: "transitional" });
    expect(vmBadge({ status: 3, isRestarting: false }).label).toBe("Running");
    expect(allowedActions(3, false, true)).toEqual(["Stop", "ForceStop"]);
  });

  it("gives way to what comes after it", () => {
    expect(vmBadge({ status: "Stopping", isRestarting: false }).label).toBe("Stopping");
  });
});
