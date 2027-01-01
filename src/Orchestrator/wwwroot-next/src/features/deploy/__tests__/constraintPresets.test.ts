import { describe, it, expect } from "vitest";
import { CONSTRAINT_PRESETS, isComplete, publicIpAdvice, sameConstraint, togglePreset } from "../constraintPresets";

const own = { target: "node.cpu.cores", operator: "gte", value: 8 };

describe("placement presets", () => {
  it("turns on and off without touching the user's own rows", () => {
    for (const { constraint } of CONSTRAINT_PRESETS) {
      const on = togglePreset([own], constraint);
      expect(on).toEqual([own, constraint]);
      expect(togglePreset(on, constraint)).toEqual([own]);
    }
  });
  it("knows a rule with a list of values again", () => {
    const rule = (value: string[]) => ({ target: "node.locality.country", operator: "in", value });
    expect(sameConstraint(rule(["DE", "NL"]), rule(["DE", "NL"]))).toBe(true);
    expect(sameConstraint(rule(["DE", "NL"]), rule(["DE"]))).toBe(false);
  });
  it("offers a public address only with a fast bandwidth plan that has no such rule yet", () => {
    expect([0, 1, 2, 3].map((tier) => publicIpAdvice(tier, [own]) !== null)).toEqual([false, false, true, true]);
    const offered = publicIpAdvice(3, [])!;
    expect(CONSTRAINT_PRESETS.find((p) => p.label === "Public IP")!.constraint).toEqual(offered);
    expect(publicIpAdvice(3, [own, offered])).toBeNull();
  });
  it("leaves rows still being filled in out of the count", () => {
    expect(isComplete({ target: "", operator: "", value: "" })).toBe(false);
    expect(isComplete({ target: "node.tags", operator: "", value: "" })).toBe(false);
    expect(isComplete({ target: "node.locality.country", operator: "in", value: [] })).toBe(false);
    expect(isComplete({ target: "node.gpu.present", operator: "eq", value: false })).toBe(true);
    expect(isComplete({ target: "node.cpu.cores", operator: "gte", value: 0 })).toBe(true);
  });
});
