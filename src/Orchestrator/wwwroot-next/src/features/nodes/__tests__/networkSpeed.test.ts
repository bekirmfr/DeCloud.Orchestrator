import { describe, expect, it } from "vitest";
import { mbps, sharedBy, slowerThanPlan } from "../networkSpeed";

const measured = (down: number, up: number) => ({
  downloadBitsPerSecond: down * 1e6, uploadBitsPerSecond: up * 1e6,
  slowerBitsPerSecond: Math.min(down, up) * 1e6, measuredAt: "2026-12-29T00:00:00Z",
});

describe("a node's network speed", () => {
  it("is shown in Mbps", () => {
    expect(mbps(4_184_000)).toBe("4.2 Mbps");
    expect(mbps(93_700_000)).toBe("94 Mbps");
  });

  it("gives a warning when one direction is slower than the plan", () => {
    expect(slowerThanPlan(measured(90, 4.2), 1)).toContain("up to 50 Mbps. It was measured at 90 Mbps down and 4.2 Mbps up");
    expect(slowerThanPlan(measured(90, 50), 1)).toBeNull();
  });

  it("comes with how many VMs share it", () => {
    expect(sharedBy(0)).toBe("no other VM uses it now");
    expect(sharedBy(1)).toBe("shared with 1 other VM");
    expect(sharedBy(6)).toBe("shared with 6 other VMs");
  });

  it("says nothing without a measurement or a limit", () => {
    expect(slowerThanPlan(null, 2)).toBeNull();
    expect(slowerThanPlan(measured(1, 1), 3)).toBeNull();
  });
});
