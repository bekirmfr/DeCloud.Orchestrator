import { describe, it, expect } from "vitest";
import { copySummary } from "../vmCopies";

const progress = (copied: number, blocksPerMinute: number | null) =>
  ({ copied, total: 2750, blocksPerMinute, checkedAt: "2026-12-23T10:45:00Z" });

const vm = (extra: object) => ({
  status: 3,
  spec: { virtualCpuCores: 1, memoryBytes: 1, diskBytes: 1, replicationFactor: 1 },
  ...extra,
});

describe("copySummary", () => {
  it("is null for a VM that keeps no copies", () => {
    expect(copySummary(vm({ spec: { virtualCpuCores: 1, memoryBytes: 1, diskBytes: 1, replicationFactor: 0 } }))).toBeNull();
  });

  it("says how far the first copy is, and names no full copy yet", () => {
    const s = copySummary(vm({ copyProgress: progress(550, 20) }))!;
    expect(s.fullCopyAt).toBeNull();
    expect(s.copying).toMatchObject({ copied: 550, total: 2750, percent: 20, speed: "20 blocks/min", timeLeft: "about 1.8 h" });
  });

  it("shows the last full copy next to the newer version that is being copied", () => {
    const s = copySummary(vm({ copyProgress: progress(2700, 25), currentManifestBlockCount: 2740, lastLazysyncAt: "2026-12-23T10:40:00Z" }))!;
    expect(s.fullCopyAt).toBe("2026-12-23T10:40:00Z");
    expect(s.copying?.timeLeft).toBe("about 2 min");
  });

  it("does not show an old date once the copy is lost", () => {
    expect(copySummary(vm({ lastLazysyncAt: "2026-12-23T10:40:00Z", currentManifestBlockCount: null }))!.fullCopyAt).toBeNull();
  });

  it("invents no time without a speed", () => {
    expect(copySummary(vm({ copyProgress: progress(550, null) }))!.copying).toMatchObject({ speed: "measuring…", timeLeft: "measuring…" });
    expect(copySummary(vm({ copyProgress: progress(550, 0) }))!.copying?.timeLeft).toMatch(/^unknown/);
    expect(copySummary(vm({ copyProgress: progress(550, 0.4) }))!.copying).toMatchObject({ speed: "0 blocks/min", timeLeft: expect.stringMatching(/^unknown/) });
  });

  it("says when the count is only the last known one", () => {
    expect(copySummary(vm({ copyProgress: progress(2725, 20) }))!.copying?.holderSilent).toBe(false);
    expect(copySummary(vm({ copyProgress: { ...progress(2725, null), holderSilent: true } }))!.copying)
      .toMatchObject({ copied: 2725, holderSilent: true });
  });

  it("shows no progress for a VM that is down", () => {
    expect(copySummary(vm({ status: "Error", copyProgress: progress(550, 20) }))!.copying).toBeNull();
  });
});
