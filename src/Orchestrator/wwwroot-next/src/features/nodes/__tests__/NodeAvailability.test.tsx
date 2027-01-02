import { renderToStaticMarkup } from "react-dom/server";
import { expect, it } from "vitest";
import { NodeAvailability } from "../NodeSections";
import type { OrchNode } from "../useNodes";

const GB = 1024 ** 3;
const text = (node: Partial<OrchNode>) =>
    renderToStaticMarkup(<NodeAvailability node={node as OrchNode} />).replace(/<[^>]+>/g, " ").replace(/\s+/g, " ");

it("shows what is free of what the node offers, not of what it has", () => {
    const shown = text({
        totalResources: { computePoints: 18, memoryBytes: 15 * GB, storageBytes: 1007 * GB, gpuVramBytes: 8 * GB },
        allocatedResources: { computePoints: 16, memoryBytes: 13.58 * GB, storageBytes: 906 * GB, gpuVramBytes: 8 * GB },
        freeResources: { computePoints: 10, memoryBytes: 9.68 * GB, storageBytes: 877 * GB, gpuVramBytes: 0 },
    });
    expect(shown).toContain("Compute pts 10 free of 16");
    expect(shown).toContain("Memory 9.6 GB free of 13.5 GB");
    expect(shown).toContain("Storage 877 GB free of 906 GB");
    expect(shown).toContain("Shared GPU memory 0 GB free of 8 GB");
});

it("has no line for a card that VMs can't share, and claims nothing it doesn't know", () => {
    const shown = text({ allocatedResources: { computePoints: 16, memoryBytes: GB, storageBytes: GB, gpuVramBytes: 0 } });
    expect(shown).not.toContain("GPU");
    expect(shown).not.toContain("free of");
});
