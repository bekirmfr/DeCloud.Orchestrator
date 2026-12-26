import { describe, it, expect, vi } from "vitest";
import { CHUNK_SIZE, FileSession, MAX_UNCONFIRMED, fromBase64, toBase64, type Reply } from "../fileSession";

type Command = Record<string, unknown>;

/** A session whose commands are collected, so the test plays the node. */
function setup() {
  const sent: Command[] = [];
  return { sent, session: new FileSession((c) => sent.push(c)) };
}
const settle = () => new Promise((r) => setTimeout(r, 20));

/** Answers like SftpProxyController; upload_complete carries no session id there. */
function node(command: Command, received: { bytes: number }): Reply {
  switch (command.type) {
    case "upload_start": return { type: "upload_ready", success: true, sessionId: "s1", path: command.path as string };
    case "upload_chunk":
      received.bytes += fromBase64(command.chunkData as string).length;
      return { type: "upload_progress", success: true, sessionId: "s1", bytesReceived: received.bytes };
    default: return { type: command.type as string, success: true };
  }
}

describe("FileSession", () => {
  it("gives each answer and error to the oldest unanswered command", async () => {
    const { session } = setup();
    const first = session.request({ type: "mkdir" });
    const second = session.request({ type: "list" });
    session.receive({ type: "error", success: false, message: "Path already exists" });
    session.receive({ type: "list", success: true, path: "/root" });
    await expect(first).rejects.toThrow("Path already exists");
    expect((await second).path).toBe("/root");
  });

  it("an upload ends when the node has confirmed all of it", async () => {
    const received = { bytes: 0 };
    const sent: string[] = [];
    const progress: number[] = [];
    const session: FileSession = new FileSession((c) => {
      sent.push(c.type as string);
      queueMicrotask(() => session.receive(node(c, received)));
    });
    const size = CHUNK_SIZE * 40 + 7;
    await session.upload(new Blob([new Uint8Array(size)]), "/root/a", (n) => progress.push(n));
    expect(received.bytes).toBe(size);
    expect(progress[progress.length - 1]).toBe(size);
    expect(sent.filter((t) => t === "upload_chunk")).toHaveLength(41);
    expect(sent[sent.length - 1]).toBe("upload_complete");
  });

  it("an upload waits when the node stops confirming", async () => {
    const { sent, session } = setup();
    const upload = session.upload(new Blob([new Uint8Array(CHUNK_SIZE * 100)]), "/root/a", () => {});
    session.receive({ type: "upload_ready", success: true, sessionId: "s1" });
    await settle();
    expect(sent.filter((c) => c.type === "upload_chunk")).toHaveLength(2);
    session.close("The connection to the VM was lost.");
    await expect(upload).rejects.toThrow("lost");
  });

  it.each([
    ["a quick", 100, MAX_UNCONFIRMED],
    ["a slow", 3000, 1],
  ])("on %s connection the right amount is under way", async (_, delay, expected) => {
    vi.useFakeTimers();
    try {
      let open = 0;
      const counts: number[] = [];
      const received = { bytes: 0 };
      const session: FileSession = new FileSession((c) => {
        if (c.type === "upload_chunk") counts.push(++open);
        setTimeout(() => { if (c.type === "upload_chunk") open--; session.receive(node(c, received)); }, delay);
      });
      const upload = session.upload(new Blob([new Uint8Array(CHUNK_SIZE * 300)]), "/root/a", () => {});
      await vi.advanceTimersByTimeAsync(300 * delay + 10_000);
      await upload;
      expect(Math.max(...counts.slice(200))).toBe(expected);
      expect(Math.max(...counts)).toBeLessThanOrEqual(MAX_UNCONFIRMED);
    } finally { vi.useRealTimers(); }
  });

  it("an empty file is sent without a piece", async () => {
    const sent: string[] = [];
    const session: FileSession = new FileSession((c) => { sent.push(c.type as string); queueMicrotask(() => session.receive(node(c, { bytes: 0 }))); });
    await session.upload(new Blob([]), "/root/empty", () => {});
    expect(sent).toEqual(["upload_start", "upload_complete"]);
  });

  it("a refused upload fails with the node's reason and sends nothing more", async () => {
    const { sent, session } = setup();
    const upload = session.upload(new Blob(["x"]), "/nope/a", () => {});
    session.receive({ type: "error", success: false, message: "Parent directory does not exist" });
    await expect(upload).rejects.toThrow("Parent directory");
    expect(sent).toHaveLength(1);
  });

  it("puts a download together, and fails one that breaks off", async () => {
    const { session } = setup();
    const good = session.download("/root/a", () => {});
    session.receive({ type: "download_start", success: true });
    session.receive({ type: "download_chunk", success: true, chunkData: toBase64(new Uint8Array([1, 2])), bytesSent: 2 });
    session.receive({ type: "download_chunk", success: true, chunkData: toBase64(new Uint8Array([3])), bytesSent: 3 });
    session.receive({ type: "download_complete", success: true, fileName: "a" });
    const { data, fileName } = await good;
    expect([fileName, data.size]).toEqual(["a", 3]);

    const broken = session.download("/root/b", () => {});
    session.receive({ type: "download_chunk", success: true, chunkData: "AAAA", bytesSent: 3 });
    session.close("gone");
    await expect(broken).rejects.toThrow("gone");
    await expect(session.request({ type: "list" })).rejects.toThrow("gone");
  });
});
