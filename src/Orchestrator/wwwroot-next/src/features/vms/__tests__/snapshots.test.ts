import { describe, it, expect } from "vitest";
import { moveNote, moveStages, vmBadge, type VmMove } from "../migration";
import { mostForNew, snapshotProgress, type Snapshot } from "../snapshots";

const taken: Snapshot = {
  id: "s", name: "before", state: "Copying", createdAt: "2026-12-30T10:00:00Z", blocks: 2000, copies: 3, copiesNow: 0,
  readers: "Orchestrator", perHour: 0, mostPerHour: 0.006,
};

describe("snapshots", () => {
  it("say the most that a new one can cost, with a full disk if nothing better is known", () => {
    const list = { snapshots: [], perBlockHour: 0.000001, expectedBlocks: 2000, mostBlocks: 20480, newVmFee: 0 };
    expect(mostForNew(list, 3)).toBeCloseTo(0.006);
    expect(mostForNew({ ...list, expectedBlocks: null }, 1)).toBeCloseTo(0.02048);
  });

  it("show how far copying is, and nothing once it is ready", () => {
    const progress = { copied: 500, total: 2000, blocksPerMinute: 100, checkedAt: "" };
    expect(snapshotProgress({ ...taken, progress })).toEqual({ text: "500 of 2,000 blocks · 100 blocks/min · about 15 min left", percent: 25 });
    expect(snapshotProgress({ ...taken, state: "Ready", progress })).toBeNull();
    expect(snapshotProgress(taken)).toBeNull();
  });
});

describe("going back to a snapshot", () => {
  const move: VmMove = { targetNodeName: "", waitForOwner: false, staysOnNode: true, snapshotId: "s", step: "Copying", blocksThere: 10, blocksTotal: 40 };

  it("is told apart from changing the size", () => {
    expect(moveNote(move)).toBe("going back to a snapshot");
    expect(vmBadge({ status: 6, move: { ...move, step: "Stopping" } }).label).toBe("Going back");
    expect(vmBadge({ status: 3, move }).label).toBe("Running");
  });

  it("goes through three steps", () => {
    expect(moveStages(move).map((s) => [s.state, s.percent])).toEqual([["now", 25], ["next", undefined], ["next", undefined]]);
    expect(moveStages({ ...move, step: "Starting" }).map((s) => s.state)).toEqual(["done", "done", "now"]);
  });
});
