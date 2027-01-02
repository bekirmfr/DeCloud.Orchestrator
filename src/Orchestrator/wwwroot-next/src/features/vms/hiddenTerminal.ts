import type { Api } from "../../api/client";
import type { Login } from "./ConnectForm";
import { WRONG_LOGIN } from "./fileConnection";
import { openProxy, REFUSED } from "./proxyUrl";

// An ordinary login to the VM's terminal that nobody sees: the page types lines and reads
// what comes back.

/** Reads the terminal's output, which arrives in pieces. */
export class TerminalOutput {
  protected text = "";
  private messages = 0;

  /** `marker` is echoed at the end of a typed line, followed by ":$?". What was typed has the "$?" there, so only the answer matches. */
  constructor(private readonly marker: string) {}

  /** True once the VM's own shell has said something, so that it is ready to be typed into. */
  get ready() { return this.messages > 2; }
  /** The node answers "Connecting to …" first, then whether the login worked. */
  get refused() { return this.messages === 2 && this.text.startsWith(REFUSED); }

  add(piece: string): void {
    this.text = ++this.messages <= 3 ? piece : this.text + piece;
  }

  /** Null while the line runs, "" when it is done, or the last thing it said before it failed. */
  get end(): string | null {
    const done = new RegExp(`${this.marker}:(\\d+)`).exec(this.text);
    if (!done) return null;
    if (done[1] === "0") return "";
    const said = this.text.slice(0, done.index).replace(/\x1b\[[0-9;?]*[a-zA-Z]/g, "").split(/[\r\n]+/).map((l) => l.trim());
    return said.filter(Boolean).pop() ?? "It stopped without a reason.";
  }
}

/**
 * Settles when `onOutput` calls `end`. It is called for everything the VM says once the shell is
 * ready. `signal` hangs up, which stops what runs there.
 */
export function hiddenTerminal<T extends TerminalOutput>(
  api: Api, vmId: string, login: Login, output: T,
  onOutput: (output: T, send: (text: string) => void, end: (error?: Error) => void) => void,
  { signal, patience, tooLong, stopped }: { signal: AbortSignal; patience: number; tooLong: string; stopped: string },
): Promise<void> {
  return new Promise((resolve, reject) => {
    let ws: WebSocket | null = null;
    const end = (error?: Error) => {
      clearTimeout(timer);
      ws?.close();
      if (error) reject(error); else resolve();
    };
    const timer = setTimeout(() => end(new Error(tooLong)), patience);
    signal.addEventListener("abort", () => end(new Error(stopped)));

    void openProxy(api, "terminal-proxy", vmId, login).then((socket) => {
      if (signal.aborted) { socket.close(); return; }
      ws = socket;
      ws.binaryType = "arraybuffer";
      const decoder = new TextDecoder();
      ws.onmessage = (e) => {
        output.add(typeof e.data === "string" ? e.data : decoder.decode(e.data as ArrayBuffer, { stream: true }));
        if (output.refused) end(new Error(WRONG_LOGIN));
        else if (output.ready) onOutput(output, (text) => socket.send(text), end);
      };
      ws.onclose = () => end(new Error("The connection to the VM was lost. Check that it is running."));
    }, end);
  });
}
