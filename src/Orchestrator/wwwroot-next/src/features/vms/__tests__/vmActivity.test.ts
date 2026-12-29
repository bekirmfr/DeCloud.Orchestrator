import { describe, expect, it } from "vitest";
import { activityBy, activityTone, inLocalTime, shortTime } from "../vmActivity";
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

  it("shows the time, and the day when it wasn't today", () => {
    const now = new Date(2026, 11, 28, 9, 0);
    expect(shortTime(new Date(2026, 11, 28, 8, 25).toISOString(), now)).toMatch(/^\D*8:25/);
    expect(shortTime(new Date(2026, 11, 27, 8, 25).toISOString(), now)).toMatch(/27.*8:25/);
  });

  it("shows a deadline in local time, like the VM's page", () => {
    const local = new Date(Date.UTC(2026, 11, 30, 14, 58)).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
    expect(inLocalTime("Migrate the VM by 30 Dec 2026 14:58 UTC. After that")).toBe(`Migrate the VM by ${local}. After that`);
    expect(inLocalTime("No time in here.")).toBe("No time in here.");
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
