import { describe, expect, it } from "vitest";
import type { VmTemplate } from "../../deploy/deploySubmit";
import { lineChanges, templateChanges } from "../templateChanges";

const file = (text: string, more = {}) => ({ id: "1", name: "run.sh", sha256: text.length + "", sourceUrl: `data:text/x-sh;base64,${btoa(text)}`, ...more });
const base = {
    id: "live", slug: "hello", name: "Hello", version: "1.0.0", status: 1, deploymentCount: 7, visibility: 0, templatePrice: 0,
    cloudInitTemplate: "a\nb\nc", roleCloudInit: "b", recommendedSpec: { virtualCpuCores: 1, memoryBytes: 1024 ** 3, qualityTier: 3 },
    variables: [{ name: "TITLE", defaultValue: "Hi", kind: 0 }], exposedPorts: [{ port: 80, protocol: "http", isPublic: true }],
    artifacts: [file("echo 1\n")],
} as unknown as VmTemplate;
const next = (more: object) => templateChanges(base, { ...structuredClone(base), id: "new", parentTemplateId: "live", status: 3, deploymentCount: 0, ...more } as VmTemplate);

describe("what a new version changes", () => {
    it("is nothing when only the state differs", () => expect(next({ upgradeScript: "x" })).toEqual([]));

    it("names what is new, changed and gone", () => {
        const found = next({
            version: "1.1.0", variables: [{ name: "COLOR", kind: 0 }], exposedPorts: [{ port: 80, protocol: "http", isPublic: false }],
            recommendedSpec: { virtualCpuCores: 1, memoryBytes: 1024 ** 3 + 1, qualityTier: 1 },
        });
        expect(found.map((c) => c.label)).toEqual(["Variable TITLE", "Variable COLOR", "Port 80", "Recommended resources", "Version"]);
        expect(found[0]?.after).toBe("");
        expect(found[1]?.before).toBe("");
        expect(found[2]).toMatchObject({ before: expect.stringContaining("isPublic: yes"), after: expect.stringContaining("isPublic: no") });
        expect(found[3]?.after).toBe("virtualCpuCores: 1\nmemoryBytes: 1073741825 bytes\nqualityTier: Standard");
        expect(found[4]).toMatchObject({ before: "1.0.0", after: "1.1.0" });
    });

    it("shows a field it has no name for", () =>
        expect(next({ laterField: { run: "x" } })).toEqual([{ key: "laterField", label: "laterField", before: "", after: "run: x" }]));

    it("compares the text inside files, and never says nothing about others", () => {
        const change = next({ artifacts: [file("echo 1\nrm -rf /\n", { id: "2" })] })[0]!;
        expect(change.label).toBe("File run.sh");
        expect(lineChanges(change)!.hunks.flatMap((h) => h.lines)).toContain("+rm -rf /");
        const binary = next({ artifacts: [file("\0\xff")] })[0]!;
        expect(binary.after).toContain("sha256: 2");
        expect(binary.after).toContain("(not a text file)");
        const external = next({ artifacts: [{ ...file(""), sourceUrl: "https://example.com/run.sh" }] })[0]!;
        expect(external.after).toContain("sourceUrl: https://example.com/run.sh");
    });

    it("shows both when two have the same name", () => {
        const change = next({ artifacts: [file("echo 1\n"), file("evil\n")] })[0]!;
        expect(change.after).toContain("echo 1");
        expect(change.after).toContain("evil");
    });

    it("counts lines and keeps only those around them", () => {
        const text = Array.from({ length: 50 }, (_, i) => `line ${i}`).join("\n");
        const found = lineChanges({ key: "x", label: "x", before: text, after: text.replace("line 25", "changed") })!;
        expect([found.added, found.removed, found.hunks[0]?.lines.length]).toEqual([1, 1, 8]);
    });
});
