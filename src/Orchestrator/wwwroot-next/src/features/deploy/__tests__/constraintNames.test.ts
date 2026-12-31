import { describe, it, expect } from "vitest";
import type { NodeAdvertisement } from "../../nodes/useNodes";
import { countryName, describeConstraint, describeRejection, operatorChoices, targetGroups, valueChoices } from "../constraintNames";
import type { ConstraintVocabulary } from "../deploySubmit";

const VOCAB: ConstraintVocabulary = {
  targets: ["node.brandNew", "node.country", "node.cpu.cores", "node.locality.country", "node.locality.locationMismatch"],
  targetTypes: { "node.brandNew": "String", "node.country": "String", "node.cpu.cores": "Numeric", "node.locality.country": "String" },
  operators: ["eq", "gt", "gte", "in", "lte", "not_in"],
  operatorTargetTypes: { eq: ["String", "Numeric"], gt: ["Numeric"], gte: ["Numeric"], lte: ["Numeric"], in: ["String"], not_in: ["String"] },
};
const NODES: NodeAdvertisement[] = [
  { nodeId: "1", country: "TR", countryConfirmed: true }, { nodeId: "2", country: "DE", countryConfirmed: true },
  { nodeId: "3", country: "DE", countryConfirmed: true }, { nodeId: "4", country: "ZZ" }, { nodeId: "5", country: "FR", countryConfirmed: false },
];

describe("constraint names", () => {
  it("offers what the server knows, by name, and nothing that it doesn't", () => {
    expect(targetGroups(VOCAB)).toEqual([
      ["Location", ["node.locality.country"]],
      ["Hardware", ["node.cpu.cores"]],
      ["Other", ["node.brandNew"]],       // no name yet: still offered, under its own
    ]);
  });
  it("offers only confirmed countries that have a node, once each", () => {
    expect(valueChoices("node.locality.country", NODES, [])?.map((c) => c.label)).toEqual(["Germany", "Türkiye"]);
    expect(countryName("ZZ")).toBeNull();
  });
  it("keeps what a stored constraint uses, even if it is no longer offered", () => {
    expect(valueChoices("node.locality.country", NODES, ["FR"])?.map((c) => c.label)).toContain("France");
    expect(operatorChoices(VOCAB, "node.cpu.cores", "gt")).toEqual(["gte", "lte", "gt"]);
    expect(valueChoices("node.brandNew", NODES, "x")).toBeNull();
  });
  it("says which constraint left a node out", () => {
    const sent = [{ target: "node.locality.country", operator: "in", value: ["DE"] }];
    expect(describeRejection("Constraint #0 failed: node.locality.country in [DE]", sent)).toBe("Country is one of Germany");
    expect(describeRejection("Constraint #0 failed: node.locality.country: the node's country is not confirmed", sent))
      .toBe("Country is one of Germany (country not confirmed)");
    expect(describeRejection("Constraint #1 failed: node.cpu.architecture eq x86_64", sent)).toBe("another processor type");
    expect(describeRejection("Constraint #1 failed: node.platformOwned eq true", sent)).toBe("earned credits only pay on DeCloud's own nodes");
    expect(describeRejection("Load average too high: 9.5", sent)).toBe("Load average too high: 9.5");
  });
  it("shows prices by the month and compares them by the hour", () => {
    const first = valueChoices("node.price.storage", NODES, "")![0]!;
    expect(first.value).toBeCloseTo(0.04 / 720, 12);
    expect(describeConstraint({ target: "node.price.storage", operator: "lte", value: first.value }))
      .toBe("Storage and copy price is at most 0.04 credits/month per GB");
    expect(describeConstraint({ target: "node.price.cpu", operator: "lte", value: 0.004 })).toBe("CPU price is at most 2.88 credits/month per core");
  });
  it("reads as a sentence", () => {
    expect(describeConstraint({ target: "node.locality.country", operator: "in", value: ["DE", "FR"] })).toBe("Country is one of Germany, France");
    expect(describeConstraint({ target: "node.gpu.vramBytes", operator: "gte", value: 16 * 1024 ** 3 })).toBe("GPU memory is at least 16 GB");
    expect(describeConstraint({ target: "node.gpu.present", operator: "eq", value: true })).toBe("Has a GPU is yes");
  });
});
