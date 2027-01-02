import { renderToStaticMarkup } from "react-dom/server";
import { expect, it } from "vitest";
import { NodeCapacity } from "../NodeSections";
import type { OrchNode } from "../useNodes";

const GB = 1024 ** 3;
const text = (node: Partial<OrchNode>) =>
    renderToStaticMarkup(<NodeCapacity node={node as OrchNode} />).replace(/<[^>]+>/g, " ").replace(/\s+/g, " ");

it("shows what is free of what the node offers, not of what it has", () => {
    const shown = text({
        gpuModel: "RTX 4060",
        totalResources: { computePoints: 18, memoryBytes: 15 * GB, storageBytes: 1007 * GB, gpuVramBytes: 8 * GB },
        allocatedResources: { computePoints: 16, memoryBytes: 13.58 * GB, storageBytes: 906 * GB, gpuVramBytes: 8 * GB },
        freeResources: { computePoints: 10, memoryBytes: 9.68 * GB, storageBytes: 877 * GB, gpuVramBytes: 0 },
    });
    expect(shown).toContain("Compute points 10 free of 16");
    expect(shown).toContain("Memory 9.6 GB free of 13.5 GB");
    expect(shown).toContain("Storage 877 GB free of 906 GB");
    expect(shown).toContain("Shared GPU memory 0 GB free of 8 GB RTX 4060");
});

it("says when there is no card, or none to share, and claims nothing it doesn't know", () => {
    const shown = text({ allocatedResources: { computePoints: 16, memoryBytes: GB, storageBytes: GB, gpuVramBytes: 0 } });
    expect(shown).toContain("GPU None");
    expect(shown).not.toContain("free of");
    expect(text({ gpuModel: "RTX 4060" })).toContain("GPU Not shared RTX 4060");
});
