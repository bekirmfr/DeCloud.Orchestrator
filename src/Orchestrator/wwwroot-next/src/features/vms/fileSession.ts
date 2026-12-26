// The file browser's conversation with the node (SftpProxyController), without
// the socket or the screen. The node handles commands one after the other and
// ends each with exactly one answer, and its errors don't say which command they
// belong to. So the oldest unanswered command owns the next answer.

/** What the node sends. Which fields are set depends on `type`. */
export interface Reply {
  type: string;
  success?: boolean;
  message?: string;
  errorCode?: string;
  path?: string;
  fileName?: string;
  sessionId?: string;
  chunkData?: string;
  bytesSent?: number;
  bytesReceived?: number;
  files?: unknown[];
}

interface Waiting {
  resolve: (r: Reply) => void;
  reject: (e: Error) => void;
  onPart?: (r: Reply) => void;
}

export const CHUNK_SIZE = 16 * 1024;
/** Pieces of an upload the node hasn't confirmed yet: at most 1 MB. */
export const MAX_UNCONFIRMED = 64;
// What the browser has been handed can't be taken back: after a cancel it is still
// sent, before the node hears that the connection is closed. So only about this
// much time's worth is under way, which is little on a slow connection.
const QUICK_MS = 1000;
const SLOW_MS = 2000;

/** A refusal by the node, with its code, such as PATH_NOT_FOUND. */
export class Refused extends Error {
  constructor(message: string, readonly code?: string) { super(message); }
}

export class FileSession {
  private waiting: Waiting[] = [];
  private closed: Error | null = null;

  constructor(private readonly sendRaw: (command: Record<string, unknown>) => void) {}

  /** Send a command; settles with the node's answer. `onPart` gets the pieces of a download. */
  request(command: Record<string, unknown>, onPart?: (r: Reply) => void): Promise<Reply> {
    if (this.closed) return Promise.reject(this.closed);
    return new Promise((resolve, reject) => {
      this.waiting.push({ resolve, reject, onPart });
      this.sendRaw(command);
    });
  }

  receive(reply: Reply): void {
    if (reply.type === "connected") return; // not an answer to a command
    if (reply.type === "download_start" || reply.type === "download_chunk") {
      this.waiting[0]?.onPart?.(reply);
      return;
    }
    const command = this.waiting.shift();
    if (reply.type === "error" || reply.success === false) {
      command?.reject(new Refused(reply.message || "The VM refused this.", reply.errorCode));
    } else {
      command?.resolve(reply);
    }
  }

  /** The connection is gone: everything still unanswered has failed. */
  close(reason: string): void {
    this.closed = new Error(reason);
    for (const w of this.waiting.splice(0)) w.reject(this.closed);
  }

  async upload(file: Blob, path: string, onProgress: (bytes: number) => void): Promise<void> {
    const { sessionId } = await this.request({ type: "upload_start", path, fileSize: file.size });

    const unconfirmed = new Set<Promise<void>>();
    let allowed = 2;
    // An empty file has no pieces: the node refuses empty ones.
    for (let offset = 0; offset < file.size; offset += CHUNK_SIZE) {
      const bytes = new Uint8Array(await file.slice(offset, offset + CHUNK_SIZE).arrayBuffer());
      const sentAt = Date.now();
      const sent = this.request({ type: "upload_chunk", sessionId, chunkData: toBase64(bytes) }).then((r) => {
        unconfirmed.delete(sent);
        const took = Date.now() - sentAt;
        if (took < QUICK_MS) allowed = Math.min(MAX_UNCONFIRMED, allowed + 1);
        else if (took > SLOW_MS) allowed = Math.max(1, allowed - 1);
        onProgress(r.bytesReceived ?? 0);
      });
      sent.catch(() => { /* awaited below; this keeps the browser from reporting it twice */ });
      unconfirmed.add(sent);
      while (unconfirmed.size >= allowed) await Promise.race(unconfirmed);
    }
    await Promise.all(unconfirmed);

    await this.request({ type: "upload_complete", sessionId });
  }

  async download(path: string, onProgress: (bytes: number) => void): Promise<{ data: Blob; fileName: string }> {
    const parts: Uint8Array[] = [];
    const done = await this.request({ type: "download", path }, (r) => {
      if (r.type !== "download_chunk") return;
      parts.push(fromBase64(r.chunkData ?? ""));
      onProgress(r.bytesSent ?? 0);
    });
    return { data: new Blob(parts), fileName: done.fileName || "download" };
  }
}

export function toBase64(bytes: Uint8Array): string {
  let bin = "";
  for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(bin);
}

export function fromBase64(text: string): Uint8Array {
  const bin = atob(text);
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  return bytes;
}
