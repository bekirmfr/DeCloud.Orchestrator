import { describe, it, expect } from "vitest";
import type { NodeAdvertisement } from "../../nodes/useNodes";
import { describeRejection } from "../constraintNames";
import { gpuChoices, NO_GPU, SHARED_GPU, WHOLE_GPU } from "../gpuChoice";

const node = (supportsProxiedGpu: boolean) => ({ nodeId: "n", capabilities: { supportsProxiedGpu } }) as NodeAdvertisement;

describe("gpuChoices", () => {
  const plain = { requiresGpu: false, defaultGpuMode: 0 };

  it("lets a plain VM share a card when an online node shares one", () => {
    expect(gpuChoices(plain, [node(false), node(true)])).toEqual([NO_GPU, SHARED_GPU]);
    expect(gpuChoices(plain, [node(false)])).toEqual([NO_GPU]);
    expect(gpuChoices(plain, [])).toEqual([NO_GPU]);
  });

  it("offers no card with Alpine, which can't use a shared one", () => {
    expect(gpuChoices(plain, [node(true)], "alpine-3.25")).toEqual([NO_GPU]);
    expect(gpuChoices(plain, [node(true)], "debian-12")).toEqual([NO_GPU, SHARED_GPU]);
  });

  it("never offers None for a template that comes with a card, which the server would give it anyway", () => {
    expect(gpuChoices({ requiresGpu: true, defaultGpuMode: 2 }, [])).toEqual([WHOLE_GPU, SHARED_GPU]);
  });
});

it("says in words that a node has no card for the VM", () => {
  expect(describeRejection("Derived from GpuMode=Proxied: node.gpu.proxiedAvailable eq True", [])).toBe("it has no graphics card to share");
});
