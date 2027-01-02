import { expect, it } from "vitest";
import { delivered } from "../processorSpeed";

it("says what a node's processor delivered in the test", () => {
  const measured = { claimedCores: 8, measuredAt: "2026-12-29T00:00:00Z" };
  expect(delivered({ ...measured, coresDelivered: 5.2 })).toBe("does the work of 5.2 cores");
  expect(delivered({ ...measured, coresDelivered: 1 })).toBe("does the work of 1 core");
});
