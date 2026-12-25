import type { Login } from "./ConnectForm";
import { FileSession, type Reply } from "./fileSession";
import { proxyUrl } from "./proxyUrl";

export const WRONG_LOGIN = "Wrong username or password.";

/** One file connection to a VM. */
export interface FileConnection {
  /** Settles once: the session to use, or why there is none. */
  ready: Promise<FileSession>;
  /** Ends it on purpose. The node then removes an unfinished upload. */
  close(): void;
}

/** `onEnd` is called when the connection ends by itself, before or after it was ready. */
export function openFileConnection(
  vmId: string, login: Login, getToken: () => Promise<string | null>, onEnd: (reason: string) => void = () => {},
): FileConnection {
  let ws: WebSocket | null = null;
  let connected = false;
  let over = false;
  let reason = "";
  const session = new FileSession((command) => ws?.send(JSON.stringify(command)));

  let settle!: (s: FileSession) => void;
  let fail!: (e: Error) => void;
  const ready = new Promise<FileSession>((resolve, reject) => { settle = resolve; fail = reject; });
  ready.catch(() => { /* whoever waits for it handles this */ });

  const end = (why: string) => {
    if (over) return;
    over = true;
    session.close(why);
    fail(new Error(why));
    ws?.close();
  };
  const ended = (why: string) => { if (!over) { end(why); onEnd(why); } };

  void getToken().catch(() => null).then((token) => {
    if (over) return;
    if (!token) { ended("Your sign-in couldn't be checked. Sign in and try again."); return; }
    ws = new WebSocket(proxyUrl("sftp-proxy", vmId, login, token));
    ws.onmessage = (e) => {
      let r: Reply;
      try { r = JSON.parse(e.data as string) as Reply; } catch { return; }
      if (r.type === "connected") { connected = true; settle(session); }
      // The node closes after this one. The SSH server's own words for a refused login
      // name its login methods, which reads like a hint.
      else if (r.errorCode === "SESSION_ERROR") reason = /permission denied/i.test(r.message ?? "") ? WRONG_LOGIN : r.message ?? "";
      else session.receive(r);
    };
    ws.onclose = () => ended(reason || (connected ? "The connection to the VM was lost." : "Couldn't connect to the VM. Check that it is running."));
  });

  return { ready, close: () => end("Closed.") };
}
