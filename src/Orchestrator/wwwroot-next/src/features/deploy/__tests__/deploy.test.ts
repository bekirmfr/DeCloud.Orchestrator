import { describe, it, expect } from "vitest";
import { shouldRevealPassword, takesSshKeys, type VmTemplate } from "../deploySubmit";
import { runwayDays, creditNeeded, templateFee, specFloorErrors, allowedQualityTiers, allowedBandwidthTiers, CUSTOMIZE_HINTS, resolveImageId, operatorsForTarget, valueIsList, scalarKindForType, constraintTargetGroup, REPLICATION_VALUES, REPLICATION_FACTORS } from "../useDeploy";

describe("REPLICATION_VALUES — grounded against VmService's allowed set", () => {
  it("offers exactly the server-accepted factors {0,1,3,5}, each labeled", () => {
    expect([...REPLICATION_VALUES]).toEqual([0, 1, 3, 5]);
    for (const r of REPLICATION_VALUES) expect(REPLICATION_FACTORS[r]).toBeTruthy();
  });
});
import { valueToText, textToValue } from "../ConstraintBuilder";
import { freshConstraint } from "../constraintNames";
import type { ConstraintVocabulary } from "../deploySubmit";

const VOCAB: ConstraintVocabulary = {
  targets: ["node.locality.country", "node.cpu.cores", "node.gpu.present", "node.tags"],
  targetTypes: {
    "node.locality.country": "String",
    "node.cpu.cores": "Numeric",
    "node.gpu.present": "Boolean",
    "node.tags": "StringList",
  },
  operators: ["eq", "neq", "in", "not_in", "contains", "contains_all"],
  operatorTargetTypes: {
    eq: ["String", "Numeric", "Boolean"],
    neq: ["String", "Numeric", "Boolean"],
    in: ["String", "Numeric"],
    not_in: ["String", "Numeric"],
    contains: ["StringList"],
    contains_all: ["StringList"],
  },
};

describe("constraint builder helpers — data-driven from the vocabulary", () => {
  it("operatorsForTarget filters operators by the target's value type", () => {
    expect(operatorsForTarget(VOCAB, "node.locality.country")).toEqual(["eq", "neq", "in", "not_in"]);
    expect(operatorsForTarget(VOCAB, "node.gpu.present")).toEqual(["eq", "neq"]);
    expect(operatorsForTarget(VOCAB, "node.tags")).toEqual(["contains", "contains_all"]);
    expect(operatorsForTarget(undefined, "node.cpu.cores")).toEqual([]);
    expect(operatorsForTarget(VOCAB, "")).toEqual([]);
  });
  it("valueIsList marks membership/collection operators", () => {
    expect(valueIsList("in")).toBe(true);
    expect(valueIsList("contains_all")).toBe(true);
    expect(valueIsList("eq")).toBe(false);
    expect(valueIsList("contains")).toBe(false);
  });
  it("scalarKindForType maps value types to input kinds", () => {
    expect(scalarKindForType("Numeric")).toBe("number");
    expect(scalarKindForType("Boolean")).toBe("boolean");
    expect(scalarKindForType("String")).toBe("text");
    expect(scalarKindForType(undefined)).toBe("text");
  });
  it("constraintTargetGroup groups by the node.<group> segment", () => {
    expect(constraintTargetGroup("node.locality.country")).toBe("locality");
    expect(constraintTargetGroup("node.cpu.cores")).toBe("cpu");
  });
  it("textToValue parses lists and scalars per operator/kind", () => {
    expect(textToValue("US, DE ,FR", true, "text")).toEqual(["US", "DE", "FR"]);
    expect(textToValue("8", false, "number")).toBe(8);
    expect(textToValue("true", false, "boolean")).toBe(true);
    expect(textToValue("x86_64", false, "text")).toBe("x86_64");
  });
  it("valueToText renders stored values for display", () => {
    expect(valueToText(["US", "DE"])).toBe("US, DE");
    expect(valueToText(true)).toBe("true");
    expect(valueToText(8)).toBe("8");
    expect(valueToText(null)).toBe("");
  });
  it("a new row starts with the usual comparison and a value to match", () => {
    expect(freshConstraint(VOCAB, [], "node.locality.country")).toEqual({ target: "node.locality.country", operator: "in", value: [] });
    expect(freshConstraint(VOCAB, [], "node.gpu.present")).toEqual({ target: "node.gpu.present", operator: "eq", value: true });
  });
});

describe("resolveImageId — pinned template OS wins over user choice", () => {
  it("keeps a template-pinned image even if the user picked another", () => {
    // OS-specific templates pin their image; overriding would break cloud-init.
    expect(resolveImageId("debian-12", "ubuntu-22.04")).toBe("debian-12");
  });
  it("uses the user's pick when the template is OS-agnostic (no pin)", () => {
    expect(resolveImageId("", "ubuntu-22.04")).toBe("ubuntu-22.04");
    expect(resolveImageId(undefined, "windows-2022")).toBe("windows-2022");
  });
  it("returns undefined when neither is set, so the caller omits imageId (server default)", () => {
    expect(resolveImageId(undefined, undefined)).toBeUndefined();
    expect(resolveImageId("", "")).toBeUndefined();
  });
});

describe("CUSTOMIZE_HINTS — every Customize control has description-card help", () => {
  // Parity for the legacy "info cards under each selector" (DESIGN §281). This
  // is a completeness invariant, not a copy assertion: a future selector added
  // without a hint should fail here rather than ship help-less.
  it("has non-empty, non-trivial help for every customizable field", () => {
    const fields = ["cpu", "memory", "disk", "replication", "os", "tier", "bandwidth", "gpu", "gpuMemory"] as const;
    for (const f of fields) {
      expect(CUSTOMIZE_HINTS[f], `missing hint for '${f}'`).toBeTruthy();
      expect(CUSTOMIZE_HINTS[f].length).toBeGreaterThan(10);
    }
  });
});

describe("shouldRevealPassword — verbatim legacy sniff (VM passwords only)", () => {
  it("reveals a VM password (has '-', no '_')", () => {
    expect(shouldRevealPassword("k7mxq-3hwpt-9dzra-v2ncb")).toBe(true);
  });
  it("does NOT reveal system format (has '_')", () => {
    expect(shouldRevealPassword("sys_abc-123")).toBe(false);
  });
  it("does NOT reveal a format without '-'", () => {
    expect(shouldRevealPassword("plainpassword")).toBe(false);
  });
  it("handles undefined/empty", () => {
    expect(shouldRevealPassword(undefined)).toBe(false);
    expect(shouldRevealPassword("")).toBe(false);
  });
});

describe("runwayDays", () => {
  it("computes available / (cost/hr × 24)", () => {
    expect(runwayDays(48, 1)).toBe(2);        // 48 / 24 = 2 days
    expect(runwayDays(120, 0.5)).toBe(10);    // 120 / 12 = 10 days
  });
  it("returns null when cost is zero/unknown or balance missing", () => {
    expect(runwayDays(100, 0)).toBeNull();
    expect(runwayDays(100, undefined)).toBeNull();
    expect(runwayDays(undefined, 1)).toBeNull();
  });
});

describe("creditNeeded — said before the click (server is authority)", () => {
  const price = { hourlyTotal: 0.03, replicationCost: 0 };
  it("covers the hours for all VMs together", () => {
    expect(creditNeeded({ hourlyBurnRate: 0, minimumHours: 24 }, price)).toBeCloseTo(0.72);
    expect(creditNeeded({ hourlyBurnRate: 0.01, minimumHours: 24 }, price)).toBeCloseTo(0.96);
  });
  it("adds the one-time fee once", () => {
    expect(creditNeeded({ hourlyBurnRate: 0, minimumHours: 24 }, price, 5)).toBeCloseTo(5.72);
  });
  it("leaves out copies, which a new VM doesn't have yet", () => {
    expect(creditNeeded({ hourlyBurnRate: 0, minimumHours: 24 }, { hourlyTotal: 0.04, replicationCost: 0.01 })).toBeCloseTo(0.72);
  });
  it("says nothing while the balance or the price isn't known", () => {
    expect(creditNeeded(undefined, price)).toBeUndefined();
    expect(creditNeeded({ hourlyBurnRate: 0, minimumHours: 24 }, undefined)).toBeUndefined();
  });
});

describe("templateFee — same rule as the server's charge", () => {
  it("charges for Per deploy templates, by name or number", () => {
    expect(templateFee({ pricingModel: 1, templatePrice: 5, authorId: "0xA" }, "0xB")).toBe(5);
    expect(templateFee({ pricingModel: "PerDeploy", templatePrice: 5, authorId: "0xA" })).toBe(5);
  });
  it("is zero for a Free template that still has an old price", () => {
    expect(templateFee({ pricingModel: 0, templatePrice: 5 }, "0xB")).toBe(0);
    expect(templateFee({ templatePrice: 5 }, "0xB")).toBe(0);
  });
  it("is zero for the author's own template", () => {
    expect(templateFee({ pricingModel: 1, templatePrice: 5, authorId: "0xA" }, "0xA")).toBe(0);
  });
});

describe("specFloorErrors — customise pre-check (server enforces floors too)", () => {
  const GB = 1024 ** 3;
  const min = { virtualCpuCores: 2, memoryBytes: 4 * GB, diskBytes: 20 * GB };

  it("passes when the spec meets every floor", () => {
    expect(specFloorErrors({ virtualCpuCores: 2, memoryBytes: 4 * GB, diskBytes: 20 * GB }, min)).toEqual([]);
  });
  it("flags CPU below the floor", () => {
    const e = specFloorErrors({ virtualCpuCores: 1, memoryBytes: 4 * GB, diskBytes: 20 * GB }, min);
    expect(e).toHaveLength(1);
    expect(e[0]).toContain("2 cores");
  });
  it("flags every violated floor at once", () => {
    expect(specFloorErrors({ virtualCpuCores: 1, memoryBytes: 1 * GB, diskBytes: 5 * GB }, min)).toHaveLength(3);
  });
  it("no minimum declared → nothing to enforce", () => {
    expect(specFloorErrors({ virtualCpuCores: 1, memoryBytes: GB, diskBytes: GB }, null)).toEqual([]);
    expect(specFloorErrors({ virtualCpuCores: 1, memoryBytes: GB, diskBytes: GB }, undefined)).toEqual([]);
  });
  it("ignores floors the template leaves unset", () => {
    expect(specFloorErrors({ virtualCpuCores: 1, memoryBytes: GB, diskBytes: GB }, { virtualCpuCores: 1 })).toEqual([]);
  });
});

describe("allowedQualityTiers — INVERSE ordering (0=Guaranteed best, 3=Burstable worst)", () => {
  it("floor Burstable(3) allows every tier", () => {
    expect(allowedQualityTiers(3)).toEqual([0, 1, 2, 3]);
  });
  it("floor Standard(1) allows only Guaranteed and Standard", () => {
    expect(allowedQualityTiers(1)).toEqual([0, 1]);
  });
  it("floor Guaranteed(0) allows only Guaranteed — the strictest floor", () => {
    expect(allowedQualityTiers(0)).toEqual([0]);
  });
  it("undefined floor defaults to Standard(1), as the legacy modal does", () => {
    expect(allowedQualityTiers(undefined)).toEqual([0, 1]);
    expect(allowedQualityTiers(null)).toEqual([0, 1]);
  });
  it("never offers a tier the server would reject with TIER_TOO_LOW", () => {
    // MeetsFloor(tier, floor) => tier <= floor. Every offered tier must satisfy it.
    for (const floor of [0, 1, 2, 3])
      for (const t of allowedQualityTiers(floor)) expect(t <= floor).toBe(true);
  });
});

describe("allowedBandwidthTiers — NOT inverted (0=Basic lowest, 3=Unmetered)", () => {
  it("floor Basic(0) allows every tier", () => {
    expect(allowedBandwidthTiers(0)).toEqual([0, 1, 2, 3]);
  });
  it("floor Performance(2) allows Performance and Unmetered", () => {
    expect(allowedBandwidthTiers(2)).toEqual([2, 3]);
  });
  it("undefined = no declared requirement → every tier offered", () => {
    // Regression: previously defaulted to 3, so a template with no declared
    // bandwidth minimum offered only Unmetered.
    expect(allowedBandwidthTiers(undefined)).toEqual([0, 1, 2, 3]);
    expect(allowedBandwidthTiers(null)).toEqual([0, 1, 2, 3]);
  });
});

describe("takesSshKeys — whether \"SSH key only\" may be offered", () => {
  const template = (names?: string[]) => ({ id: "t", slug: "t", name: "t", variables: names?.map((name) => ({ name })) }) as VmTemplate;
  it("only for templates that put the account's keys into the VM", () => {
    expect(takesSshKeys(template(["VM_ID", "SSH_AUTHORIZED_KEYS_BLOCK"]))).toBe(true);
    expect(takesSshKeys(template(["VM_ID"]))).toBe(false);
    expect(takesSshKeys(template())).toBe(false);
  });
});
