import { describe, it, expect } from "vitest";
import { parseWallets, reportedVmId, scanSummary, blockSourceLabel, type ScanRecord } from "../useCompliance";

const A = "0x" + "a".repeat(40);
const B = "0x" + "B".repeat(40);

describe("parseWallets", () => {
  it("splits on lines and commas, drops duplicates, and reports what is malformed", () => {
    expect(parseWallets(`${A}\n${B}, ${A}\n0x123\n`)).toEqual({ valid: [A, B], invalid: ["0x123"] });
  });
  it("is empty for blank text", () => {
    expect(parseWallets("  \n ")).toEqual({ valid: [], invalid: [] });
  });
});

describe("reportedVmId", () => {
  it("reads only the vm:<id> form", () => {
    expect(reportedVmId("vm:206de1d9")).toBe("206de1d9");
    expect(reportedVmId("https://example.com/vm:1")).toBeNull();
    expect(reportedVmId("vm:")).toBeNull();
  });
});

describe("scanSummary", () => {
  const rec = (o: Partial<ScanRecord>): ScanRecord => ({ commandId: "c", status: 1, outcome: "NotScanned", orderedAt: "", ...o });

  it("shows ok only for a completed clean check", () => {
    expect(scanSummary(rec({ outcome: "Clean" })).tone).toBe("ok");
    for (const r of [rec({}), rec({ status: 0, outcome: "Clean" }), rec({ status: 2, outcome: "Clean" }), rec({ outcome: "Unscannable" }), rec({ outcome: "SomethingNew" })])
      expect(scanSummary(r).tone).not.toBe("ok");
  });
  it("flags a match and explains a failure", () => {
    expect(scanSummary(rec({ outcome: "Match" })).tone).toBe("danger");
    expect(scanSummary(rec({ status: 2, error: "VM is running" })).label).toContain("VM is running");
  });
});

it("labels block sources by their wire number", () => {
  expect(blockSourceLabel(1)).toBe("Law enforcement");
  expect(blockSourceLabel(9)).toBe("Source 9");
});
