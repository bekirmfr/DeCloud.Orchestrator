import { describe, expect, it } from "vitest";
import { mayHaveShortPassword } from "../useDirectAccess";

describe("mayHaveShortPassword", () => {
  it("is so for a VM made before new VMs got long passwords", () => {
    expect(mayHaveShortPassword("2026-12-20T10:00:00Z", false)).toBe(true);
  });
  it("is not so for a VM made since", () => {
    expect(mayHaveShortPassword("2026-12-29T23:23:38Z", false)).toBe(false);
    expect(mayHaveShortPassword("2026-12-31T10:00:00Z", false)).toBe(false);
  });
  it("is not so where SSH takes keys only", () => {
    expect(mayHaveShortPassword("2026-12-20T10:00:00Z", true)).toBe(false);
  });
});
