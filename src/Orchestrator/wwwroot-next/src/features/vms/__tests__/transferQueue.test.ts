import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { FileConnection } from "../fileConnection";
import { FileSession } from "../fileSession";
import { TransferQueue, type Transfer, type TransferWork } from "../transferQueue";

const settle = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); };

/** Connections and files the test controls by hand. */
function setup(ready: () => Promise<FileSession> = () => Promise.resolve(new FileSession(() => {}))) {
  let transfers: Transfer[] = [];
  const connections: { closed: boolean }[] = [];
  const queue = new TransferQueue(() => {
    const c = { closed: false };
    connections.push(c);
    return { ready: ready(), close: () => { c.closed = true; } } satisfies FileConnection;
  }, (t) => { transfers = t; });
  const files: Record<string, { finish: () => void; fail: (why: string) => void; progress: (n: number) => void }> = {};
  const file = (name: string) => ({
    type: "upload" as const, name, path: `/root/${name}`, size: 1000,
    work: ((_, progress) => new Promise<void>((resolve, reject) => {
      files[name] = { finish: resolve, fail: (why) => reject(new Error(why)), progress };
    })) as TransferWork,
  });
  const states = () => transfers.map((t) => t.state).join(" ");
  return { queue, files, file, states, connections, transfers: () => transfers };
}

describe("TransferQueue", () => {
  it("runs two at a time and keeps the connections until the end", async () => {
    const { queue, files, file, states, connections } = setup();
    queue.add(["a", "b", "c"].map(file));
    await settle();
    expect(states()).toBe("active active waiting");
    files.a!.finish();
    await settle();
    expect(states()).toBe("done active active");
    expect(connections).toHaveLength(2);
    files.b!.finish(); files.c!.finish();
    await settle();
    expect(states()).toBe("done done done");
    expect(connections.every((c) => c.closed)).toBe(true);
    queue.add([file("d")]);
    await settle();
    expect(states()).toBe("done done done active");
  });

  it("cancelling a running one closes its connection only, and the next one starts", async () => {
    const { queue, files, file, states, connections, transfers } = setup();
    queue.add(["a", "b", "c"].map(file));
    await settle();
    queue.cancel(transfers()[0]!.id);
    expect(connections.map((c) => c.closed)).toEqual([true, false]);
    files.a!.fail("Closed."); // what closing does to the session
    await settle();
    expect(states()).toBe("cancelled active active");
    expect(connections).toHaveLength(3);
  });

  it("cancelling a waiting one means it never starts", async () => {
    const { queue, files, file, states, transfers } = setup();
    queue.add(["a", "b", "c"].map(file));
    await settle();
    queue.cancel(transfers()[2]!.id);
    files.a!.finish(); files.b!.finish();
    await settle();
    expect(states()).toBe("done done cancelled");
    expect(files.c).toBeUndefined();
  });

  it("cancel all stops everything", async () => {
    const { queue, files, file, states, connections } = setup();
    queue.add(["a", "b", "c", "d"].map(file));
    await settle();
    queue.cancelAll();
    files.a!.fail("Closed."); files.b!.fail("Closed.");
    await settle();
    expect(states()).toBe("cancelled cancelled cancelled cancelled");
    expect(connections).toHaveLength(2);
    expect(queue.uploading()).toEqual([]);
  });

  it("one failed file doesn't stop the others, and its connection is replaced", async () => {
    const { queue, files, file, states, connections, transfers } = setup();
    queue.add(["a", "b", "c"].map(file));
    await settle();
    files.a!.fail("No space left");
    await settle();
    expect(states()).toBe("error active active");
    expect(transfers()[0]!.error).toBe("No space left");
    expect(connections[0]!.closed).toBe(true);
    expect(connections).toHaveLength(3);
  });

  it("without a connection everything that waits fails at once", async () => {
    const { queue, file, states, connections } = setup(() => Promise.reject(new Error("Couldn't connect")));
    queue.add(["a", "b", "c", "d", "e"].map(file));
    await settle();
    expect(states()).toBe("error error error error error");
    expect(connections).toHaveLength(2);
  });

  describe("speed", () => {
    beforeEach(() => { vi.useFakeTimers(); });
    afterEach(() => { vi.useRealTimers(); });
    it("follows the last seconds, not the whole transfer", async () => {
      const { queue, files, file, transfers } = setup();
      queue.add([file("a")]);
      await settle();
      vi.advanceTimersByTime(1000); files.a!.progress(500);
      expect(transfers()[0]!.speed).toBe(500);
      for (let i = 1; i <= 10; i++) { vi.advanceTimersByTime(1000); files.a!.progress(500 + i * 10); }
      expect(transfers()[0]!.speed).toBeCloseTo(10);
    });
  });
});
