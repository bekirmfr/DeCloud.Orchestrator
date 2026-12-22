import { describe, it, expect } from "vitest";
import { CONSTRAINT_PRESETS, isComplete, togglePreset } from "../constraintPresets";

const own = { target: "node.cpu.cores", operator: "gte", value: 8 };

describe("placement presets", () => {
  it("turns on and off without touching the user's own rows", () => {
    for (const { constraint } of CONSTRAINT_PRESETS) {
      const on = togglePreset([own], constraint);
      expect(on).toEqual([own, constraint]);
      expect(togglePreset(on, constraint)).toEqual([own]);
    }
  });
  it("leaves rows still being filled in out of the count", () => {
    expect(isComplete({ target: "", operator: "", value: "" })).toBe(false);
    expect(isComplete({ target: "node.tags", operator: "", value: "" })).toBe(false);
    expect(isComplete({ target: "node.locality.country", operator: "in", value: [] })).toBe(false);
    expect(isComplete({ target: "node.gpu.present", operator: "eq", value: false })).toBe(true);
    expect(isComplete({ target: "node.cpu.cores", operator: "gte", value: 0 })).toBe(true);
  });
});
