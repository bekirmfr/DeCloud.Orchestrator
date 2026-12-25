import type { FileConnection } from "./fileConnection";
import type { FileSession } from "./fileSession";

// Uploads and downloads, a few at a time, each on a connection of its own: the
// node handles the commands of one connection one after the other, so a transfer
// would otherwise block browsing. Closing the connection is also the only way to
// stop a download, and it makes the node remove an unfinished upload.

export type TransferState = "waiting" | "active" | "done" | "error" | "cancelled";

export interface Transfer {
  id: number;
  type: "download" | "upload";
  name: string;
  /** The file in the VM. */
  path: string;
  size: number;
  done: number;
  state: TransferState;
  error?: string;
  /** Bytes per second over the last few seconds; 0 while unknown. */
  speed: number;
}

export type TransferWork = (session: FileSession, progress: (bytes: number) => void) => Promise<void>;

const AT_ONCE = 2;
const SPEED_WINDOW = 5000;

interface Entry {
  view: Transfer;
  work: TransferWork;
  /** Bytes at a moment, for the speed. */
  samples: { at: number; bytes: number }[];
  connection?: FileConnection;
}

export const isOpen = (t: Transfer) => t.state === "waiting" || t.state === "active";

export class TransferQueue {
  private entries: Entry[] = [];
  private running = 0;
  private nextId = 1;

  constructor(
    private readonly open: () => FileConnection,
    private readonly changed: (transfers: Transfer[]) => void,
    private readonly finished: (transfer: Transfer) => void = () => {},
  ) {}

  add(items: (Pick<Transfer, "type" | "name" | "path" | "size"> & { work: TransferWork })[]): void {
    for (const { work, ...item } of items) {
      this.entries.push({ view: { ...item, id: this.nextId++, done: 0, state: "waiting", speed: 0 }, work, samples: [] });
    }
    this.publish();
    while (this.running < AT_ONCE && this.next()) void this.run();
  }

  cancel(id: number): void {
    const entry = this.entries.find((e) => e.view.id === id);
    if (entry) this.stop([entry], "cancelled");
  }

  cancelAll(): void { this.stop(this.entries, "cancelled"); }

  /** Forget what has ended. */
  clear(): void {
    this.entries = this.entries.filter((e) => isOpen(e.view));
    this.publish();
  }

  /** Paths in the VM that an upload is going to write. */
  uploading(): string[] {
    return this.entries.filter((e) => e.view.type === "upload" && isOpen(e.view)).map((e) => e.view.path);
  }

  private next(): Entry | undefined { return this.entries.find((e) => e.view.state === "waiting"); }

  private publish(): void { this.changed(this.entries.map((e) => e.view)); }

  private set(entry: Entry, patch: Partial<Transfer>): void {
    entry.view = { ...entry.view, ...patch };
  }

  private stop(entries: Entry[], state: "cancelled" | "error", error?: string): void {
    const stopped = entries.filter((e) => isOpen(e.view));
    for (const e of stopped) this.set(e, { state, error, speed: 0 });
    for (const e of stopped) e.connection?.close();
    this.publish();
  }

  /** Works through the queue, keeping its connection from one file to the next. */
  private async run(): Promise<void> {
    this.running++;
    let connection: FileConnection | undefined;
    for (let entry = this.next(); entry; entry = this.next()) {
      const current = entry;
      this.set(current, { state: "active" });
      this.publish();

      connection ??= this.open();
      current.connection = connection;
      let session: FileSession | undefined;
      try {
        session = await connection.ready;
        current.samples = [{ at: Date.now(), bytes: 0 }];
        await current.work(session, (bytes) => this.progress(current, bytes));
        if (current.view.state === "active") this.set(current, { state: "done", done: current.view.size, speed: 0 });
      } catch (e) {
        const { message } = e as Error;
        // After a cancel this is only the echo of closing the connection.
        const failed = current.view.state === "active";
        if (failed) this.set(current, { state: "error", error: message, speed: 0 });
        // Without a connection the waiting ones would all fail the same way, one by one.
        if (failed && !session) this.stop(this.entries.filter((x) => x.view.state === "waiting"), "error", message);
      }
      current.connection = undefined;
      // A new connection after anything unfinished: closing this one tells the node to clean up.
      if (current.view.state !== "done") { connection.close(); connection = undefined; }
      this.publish();
      this.finished(current.view);
    }
    connection?.close();
    this.running--;
  }

  private progress(entry: Entry, bytes: number): void {
    if (entry.view.state !== "active") return;
    const now = Date.now();
    entry.samples.push({ at: now, bytes });
    // Keep one sample from before the window, so that it is covered whole.
    const start = entry.samples.filter((s) => s.at <= now - SPEED_WINDOW).pop();
    entry.samples = entry.samples.filter((s) => s === start || s.at > now - SPEED_WINDOW);
    const first = entry.samples[0] ?? { at: now, bytes };
    const time = now - first.at;
    this.set(entry, { done: bytes, speed: time >= 500 ? ((bytes - first.bytes) * 1000) / time : entry.view.speed });
    this.publish();
  }
}
