import { describe, it, expect } from "vitest";
import { artifactChanges, emptyArtifact, emptyForm, emptyPort, emptyVar, toPayload, fromTemplate, enumNum, specError } from "../templateForm";
import type { VmTemplate } from "../../deploy/deploySubmit";

describe("templateForm mapping", () => {
  it("enumNum accepts a number or an enum name", () => {
    expect(enumNum(2, 0)).toBe(2);
    expect(enumNum("Private", 0)).toBe(1);
    expect(enumNum("Unmetered", 0)).toBe(3);
    expect(enumNum(undefined, 3)).toBe(3);
  });

  it("toPayload maps specs to bytes and splits/trims tags", () => {
    const p = toPayload({ ...emptyForm, name: "App", slug: "app", recMemMb: 2048, recDiskGb: 20, tags: "web, node ,, api" });
    expect(p.name).toBe("App");
    expect(p.tags).toEqual(["web", "node", "api"]);
    const rec = p.recommendedSpec as Record<string, number>;
    expect(rec.memoryBytes).toBe(2048 * 1024 * 1024);
    expect(rec.diskBytes).toBe(20 * 1024 ** 3);
  });

  it("fromTemplate round-trips spec bytes back to MB/GB", () => {
    const t = { id: "1", slug: "s", name: "N", recommendedSpec: { virtualCpuCores: 4, memoryBytes: 2048 * 1024 ** 2, diskBytes: 20 * 1024 ** 3 } } as unknown as VmTemplate;
    const f = fromTemplate(t);
    expect(f.recCpu).toBe(4);
    expect(f.recMemMb).toBe(2048);
    expect(f.recDiskGb).toBe(20);
  });

  it("keeps the recommended tier apart from the minimum through an edit", () => {
    const t = { id: "1", slug: "s", name: "N", recommendedSpec: { qualityTier: 0 }, minimumSpec: { qualityTier: 1 } } as unknown as VmTemplate;
    const p = toPayload(fromTemplate(t));
    expect((p.recommendedSpec as Record<string, number>).qualityTier).toBe(0);
    expect((p.minimumSpec as Record<string, number>).qualityTier).toBe(1);
  });

  it("specError refuses a recommended tier worse than the minimum", () => {
    expect(specError({ ...emptyForm, recQualityTier: 2, minQualityTier: 1 })).toContain("tier");
    expect(specError({ ...emptyForm, recQualityTier: 1, minQualityTier: 1 })).toBeNull();
    expect(specError({ ...emptyForm, recQualityTier: 0, minQualityTier: 1 })).toBeNull();
  });

  it("toPayload drops empty env/port/variable rows", () => {
    const p = toPayload({
      ...emptyForm, name: "A", slug: "a",
      envVars: [{ key: "", value: "x" }, { key: "K", value: "v" }],
      ports: [{ ...emptyPort, protocol: "tcp" }],
      variables: [{ ...emptyVar }],
    });
    expect(p.defaultEnvironmentVariables).toEqual({ K: "v" });
    expect(p.exposedPorts).toEqual([]);
    expect(p.variables).toEqual([]);
  });

  it("toPayload maps the form's cloud-init to roleCloudInit (composed over base server-side)", () => {
    const p = toPayload({ ...emptyForm, name: "A", slug: "a", cloudInitTemplate: "#cloud-config\npackages:\n  - nginx\n" });
    expect(p.roleCloudInit).toBe("#cloud-config\npackages:\n  - nginx\n");
    expect(p.cloudInitTemplate).toBeUndefined();
  });

  it("fromTemplate loads roleCloudInit into the editor, with a fallback to cloudInitTemplate for legacy rows", () => {
    const authored = { id: "1", slug: "s", name: "N", roleCloudInit: "#role", cloudInitTemplate: "#composed" } as unknown as VmTemplate;
    expect(fromTemplate(authored).cloudInitTemplate).toBe("#role");
    const legacy = { id: "2", slug: "s2", name: "N2", cloudInitTemplate: "#legacy" } as unknown as VmTemplate;
    expect(fromTemplate(legacy).cloudInitTemplate).toBe("#legacy");
  });

  it("fromTemplate hides platform-managed base vars from the editor", () => {
    const t = { id: "1", slug: "s", name: "N", variables: [
      { name: "SITE_TITLE", kind: 0 }, { name: "CA_PUBLIC_KEY", kind: 0 }, { name: "VM_ID", kind: 0 },
    ] } as unknown as VmTemplate;
    expect(fromTemplate(t).variables.map((v) => v.name)).toEqual(["SITE_TITLE"]);
  });
});

describe("artifactChanges", () => {
  const saved = [
    { id: "1", name: "setup.sh", type: 1, description: "", sourceUrl: "data:text/x-sh;base64,QQ==", sha256: "aa" },
    { id: "2", name: "tool", type: 0, description: "", sourceUrl: "https://example.com/tool", sha256: "b".repeat(64) },
  ];
  const rows = () => fromTemplate({ id: "t", slug: "s", name: "N", artifacts: saved } as unknown as VmTemplate).artifacts;

  it("changes nothing when the form was not touched", () => {
    expect(artifactChanges(saved, rows())).toEqual({ remove: [], update: [], add: [] });
  });
  it("adds, updates and removes", () => {
    const [script] = rows();
    const c = artifactChanges(saved, [{ ...script!, sourceUrl: "data:text/x-sh;base64,Qg==" }, { ...emptyArtifact, name: "new", mode: "inlineText", content: "hi" }]);
    expect(c.remove).toEqual(["2"]);
    expect(c.update.map((u) => u.id)).toEqual(["1"]);
    expect(c.update[0]!.body).not.toHaveProperty("sha256");   // the old hash no longer fits
    expect(c.add.map((a) => a.name)).toEqual(["new"]);
  });
  it("matches an unsaved row by name, so a retry does not add it twice", () => {
    const c = artifactChanges(saved, [...rows().slice(1), { ...emptyArtifact, name: "Setup.sh", mode: "inlineText", content: "hi" }]);
    expect(c.add).toEqual([]);
    expect(c.remove).toEqual([]);
    expect(c.update.map((u) => u.id)).toEqual(["1"]);
  });
});

describe("the way to a version for VMs that run", () => {
  const load = (upgradeScript?: string | null) => fromTemplate({ id: "t", slug: "s", name: "N", upgradeScript } as unknown as VmTemplate);

  it("keeps none, nothing to change, and a script apart", () => {
    expect(toPayload(load()).upgradeScript).toBeNull();
    expect(toPayload(load("")).upgradeScript).toBe("");
    expect(toPayload(load("echo hi\n")).upgradeScript).toBe("echo hi\n");
  });
  it("forgets a script that was not chosen in the end", () => {
    expect(toPayload({ ...load("echo hi"), upgradeWay: "nothing" }).upgradeScript).toBe("");
    expect(toPayload({ ...load("echo hi"), upgradeWay: "none" }).upgradeScript).toBeNull();
  });
});
