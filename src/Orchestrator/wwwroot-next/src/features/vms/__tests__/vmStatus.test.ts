import { describe, it, expect } from "vitest";
import { vmStatusBadge, allowedActions, normalizeStatus, vmActionOrdinal, unpaidStopTime, wasStoppedUnpaid, type VmStatus } from "../vmStatus";

describe("normalizeStatus — accepts name, ordinal, or numeric string", () => {
  it("passes through a valid name", () => {
    expect(normalizeStatus("Running")).toBe("Running");
  });
  it("maps the numeric ordinal (3 = Running)", () => {
    expect(normalizeStatus(3)).toBe("Running");
    expect(normalizeStatus(7)).toBe("Stopped");
    expect(normalizeStatus(11)).toBe("Error");
    expect(normalizeStatus(0)).toBe("Pending");
  });
  it("maps a numeric string ('3' = Running)", () => {
    expect(normalizeStatus("3")).toBe("Running");
  });
  it("out-of-range ordinal falls back to the raw value (never crashes)", () => {
    expect(normalizeStatus(99)).toBe("99");
  });
});

describe("vmStatusBadge — tones for names AND numeric ordinals", () => {
  const nameCases: Array<[VmStatus, string]> = [
    ["Running", "active"],
    ["Pending", "transitional"],
    ["Scheduling", "transitional"],
    ["Provisioning", "transitional"],
    ["Stopping", "transitional"],
    ["Deleting", "transitional"],
    ["Migrating", "transitional"],
    ["Paused", "inert"],
    ["Suspended", "inert"],
    ["Stopped", "inert"],
    ["Deleted", "inert"],
    ["Error", "error"],
  ];
  it.each(nameCases)("%s → %s", (status, tone) => {
    expect(vmStatusBadge(status).tone).toBe(tone);
  });

  it("numeric 3 (Running) → active, label 'Running'", () => {
    expect(vmStatusBadge(3)).toEqual({ label: "Running", tone: "active" });
  });
  it("numeric 7 (Stopped) → inert", () => {
    expect(vmStatusBadge(7).tone).toBe("inert");
  });
  it("numeric 11 (Error) → error", () => {
    expect(vmStatusBadge(11).tone).toBe("error");
  });
  it("Error while the VM is rebuilt from its copy → yellow 'Recovering'", () => {
    expect(vmStatusBadge("Error", true)).toEqual({ label: "Recovering", tone: "transitional" });
    expect(vmStatusBadge(11, true)).toEqual({ label: "Recovering", tone: "transitional" });
  });
  it("isRecovering changes nothing for a VM that is not in Error", () => {
    expect(vmStatusBadge("Running", true)).toEqual({ label: "Running", tone: "active" });
  });
  it("unknown status falls back to inert (never crashes)", () => {
    expect(vmStatusBadge("Wat" as VmStatus).tone).toBe("inert");
  });
});

describe("allowedActions — UX button gating (server is the authority)", () => {
  it("Stopped → only Start", () => {
    expect(allowedActions("Stopped", "Off", false)).toEqual(["Start"]);
  });
  it("numeric Stopped (7) → only Start", () => {
    expect(allowedActions(7, "Off", false)).toEqual(["Start"]);
  });
  it("Running (not paused) → Stop/Restart/ForceStop/Pause", () => {
    expect(allowedActions("Running", "Running", false)).toEqual(["Stop", "Restart", "ForceStop", "Pause"]);
  });
  it("Running + power-paused → Resume instead of Pause", () => {
    const a = allowedActions("Running", "Paused", false);
    expect(a).toContain("Resume");
    expect(a).not.toContain("Pause");
  });
  it("compliance hold → no actions", () => {
    expect(allowedActions("Stopped", "Off", true)).toEqual([]);
    expect(allowedActions("Running", "Running", true)).toEqual([]);
  });
  it("transitional/terminal states → no actions", () => {
    expect(allowedActions("Provisioning", "Off", false)).toEqual([]);
    expect(allowedActions("Error", "Off", false)).toEqual([]);
    expect(allowedActions("Deleted", "Off", false)).toEqual([]);
  });
});

describe("a VM whose owner's balance ran out", () => {
  const stopAt = "2026-12-23T09:30:00Z";
  it("shows a stop time only while running unpaid", () => {
    expect(unpaidStopTime("Running", stopAt)).not.toBeNull();
    expect(unpaidStopTime("Running", null)).toBeNull();
    expect(unpaidStopTime("Stopped", stopAt)).toBeNull();
  });
  it("tells an unpaid stop from one by the owner before the deadline", () => {
    expect(wasStoppedUnpaid("Stopped", "2026-12-23T09:33:00Z", stopAt)).toBe(true);
    expect(wasStoppedUnpaid("Stopped", "2026-12-22T20:00:00Z", stopAt)).toBe(false);
    expect(wasStoppedUnpaid("Stopped", "2026-12-23T09:33:00Z", null)).toBe(false);
  });
});

describe("vmActionOrdinal — VmAction is NUMERIC on the wire", () => {
  // VmAction.cs has no [JsonConverter(typeof(JsonStringEnumConverter))], so
  // POST /api/vms/{id}/action rejects {"action":"Stop"} with a 400. These
  // ordinals are the declaration order in VmAction.cs.
  it.each([
    ["Start", 0], ["Stop", 1], ["Restart", 2],
    ["Pause", 3], ["Resume", 4], ["ForceStop", 5],
  ] as const)("%s → %i", (action, ordinal) => {
    expect(vmActionOrdinal(action)).toBe(ordinal);
  });

  it("every action allowedActions can offer has an ordinal", () => {
    const offered = new Set([
      ...allowedActions("Running", "Running", false),
      ...allowedActions("Running", "Paused", false),
      ...allowedActions("Stopped", "Off", false),
    ]);
    for (const a of offered) expect(typeof vmActionOrdinal(a)).toBe("number");
  });
});
