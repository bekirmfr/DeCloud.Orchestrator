import type { Api } from "../../api/client";
import type { Login } from "./ConnectForm";
import { WRONG_LOGIN } from "./fileConnection";
import { openProxy, REFUSED } from "./proxyUrl";

// "Check this VM" with one click: an ordinary login to the VM's terminal that nobody sees. It
// types the line of the check and reads what the program says.

const PATIENCE = 5 * 60_000; // the test itself takes about a minute
const DONE = /vm-check-ended:(\d+)/; // what was typed has "$?" there, so only the answer matches

/** Reads the terminal's output, which arrives in pieces. */
export class CheckOutput {
  private text = "";
  private messages = 0;

  /** True once the VM's own shell has said something, so that it is ready to be typed into. */
  get ready() { return this.messages > 2; }
  /** The node answers "Connecting to …" first, then whether the login worked. */
  get refused() { return this.messages === 2 && this.text.startsWith(REFUSED); }

  add(piece: string): void {
    this.text = ++this.messages <= 3 ? piece : this.text + piece;
  }

  /** What is being tested now: "processor", "memory" or "disk". */
  get testing(): string | null {
    return [...this.text.matchAll(/Checking the (\w+)/g)].pop()?.[1] ?? null;
  }

  /** Null while it runs, "" when it is done, or why it stopped. */
  get end(): string | null {
    const done = DONE.exec(this.text);
    if (!done) return null;
    if (done[1] === "0") return "";
    const said = this.text.slice(0, done.index).replace(/\x1b\[[0-9;?]*[a-zA-Z]/g, "").split(/[\r\n]+/).map((l) => l.trim());
    return said.filter(Boolean).pop() ?? "The check stopped.";
  }
}

/** Settles when the program has ended. `signal` hangs up, which stops it. */
export function runCheck(
  api: Api, vmId: string, login: Login, newLine: () => Promise<string>,
  onTesting: (what: string) => void, signal: AbortSignal,
): Promise<void> {
  return new Promise((resolve, reject) => {
    let ws: WebSocket | null = null;
    const end = (error?: Error) => {
      clearTimeout(timer);
      ws?.close();
      if (error) reject(error); else resolve();
    };
    const timer = setTimeout(() => end(new Error("The check took too long. Try again later.")), PATIENCE);
    signal.addEventListener("abort", () => end(new Error("The check was stopped.")));

    void openProxy(api, "terminal-proxy", vmId, login).then((socket) => {
      if (signal.aborted) { socket.close(); return; }
      ws = socket;
      ws.binaryType = "arraybuffer";
      const output = new CheckOutput();
      const decoder = new TextDecoder();
      let typed = false;
      ws.onmessage = (e) => {
        output.add(typeof e.data === "string" ? e.data : decoder.decode(e.data as ArrayBuffer, { stream: true }));
        if (output.refused) { end(new Error(WRONG_LOGIN)); return; }
        if (output.ready && !typed) {
          typed = true;
          newLine().then((line) => socket.send(`${line}; echo "vm-check-ended:$?"\n`), end);
        }
        if (output.testing) onTesting(output.testing);
        if (output.end !== null) end(output.end ? new Error(output.end) : undefined);
      };
      ws.onclose = () => end(new Error("The connection to the VM was lost. Check that it is running."));
    }, end);
  });
}
