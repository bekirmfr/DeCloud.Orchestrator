import type { Api } from "../../api/client";
import type { Login } from "./ConnectForm";
import { hiddenTerminal, TerminalOutput } from "./hiddenTerminal";

// "Check this VM" with one click: types the line of the check into a hidden terminal and reads
// what the program says.

const PATIENCE = 5 * 60_000; // the test itself takes about a minute

export class CheckOutput extends TerminalOutput {
  constructor() { super("vm-check-ended"); }

  /** What is being tested now: "processor", "memory" or "disk". */
  get testing(): string | null {
    return [...this.text.matchAll(/Checking the (\w+)/g)].pop()?.[1] ?? null;
  }
}

/** Settles when the program has ended. `signal` hangs up, which stops it. */
export function runCheck(
  api: Api, vmId: string, login: Login, newLine: () => Promise<string>,
  onTesting: (what: string) => void, signal: AbortSignal,
): Promise<void> {
  let typed = false;
  return hiddenTerminal(api, vmId, login, new CheckOutput(), (output, send, end) => {
    if (!typed) {
      typed = true;
      newLine().then((line) => send(`${line}; echo "vm-check-ended:$?"\n`), end);
    }
    if (output.testing) onTesting(output.testing);
    if (output.end !== null) end(output.end ? new Error(output.end) : undefined);
  }, { signal, patience: PATIENCE, tooLong: "The check took too long. Try again later.", stopped: "The check was stopped." });
}
