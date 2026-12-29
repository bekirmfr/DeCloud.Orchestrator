import { describe, expect, it } from "vitest";
import { claimAndDelivery } from "../processorSpeed";

describe("a node's measured processor", () => {
  it("is shown next to the claim", () => {
    const measured = { measuredAt: "2026-12-29T00:00:00Z" };
    expect(claimAndDelivery({ ...measured, claimedCores: 8, coresDelivered: 5.2 }))
      .toBe("claims 8 cores, delivers the work of 5.2 of its fastest");
    expect(claimAndDelivery({ ...measured, claimedCores: 1, coresDelivered: 1 }))
      .toBe("claims 1 core, delivers the work of 1 of its fastest");
  });
});
