import { useEffect, useRef, useState } from "react";
import { useParams } from "react-router-dom";
import { Terminal } from "@xterm/xterm";
import { FitAddon } from "@xterm/addon-fit";
import { WebLinksAddon } from "@xterm/addon-web-links";
import { useAuth } from "../../auth/AuthProvider";
import { ConnectForm, Disconnected, type Login } from "./ConnectForm";
import { WRONG_LOGIN } from "./fileConnection";
import { proxyUrl } from "./proxyUrl";
import "@xterm/xterm/css/xterm.css";

// Phase 3 tail · full-page in-app terminal (opened in a new tab from the VM
// page). PASSWORD path through the orchestrator proxy — the SAME proven flow as
// the legacy terminal.html: /api/terminal-proxy/{vmId}?user=&password=&token=,
// with no /access call and no ephemeral key. The JWT rides in the `token` query
// param (a WebSocket can't send an auth header). Keystrokes are raw frames,
// resize is a {type:"resize",cols,rows} JSON frame. Output is raw bytes, cut
// anywhere: the terminal joins characters that were split over two frames.

// What the node (SshProxyController) writes after "Connecting to …" when the login is refused.
const REFUSED = "\x1b[31mAuthentication failed";

export function TerminalPage() {
  const { id = "" } = useParams();
  const { getFreshToken } = useAuth();
  const [login, setLogin] = useState<Login | null>(null);
  const [live, setLive] = useState(false);
  const [status, setStatus] = useState("");
  const [lost, setLost] = useState<string | null>(null);
  const containerRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!live || !login || !containerRef.current) return;

    const term = new Terminal({
      cursorBlink: true,
      fontFamily: '"JetBrains Mono", ui-monospace, monospace',
      fontSize: 13,
      theme: { background: "#0b0f14", foreground: "#e6e6e6" },
    });
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.loadAddon(new WebLinksAddon()); // a click opens a web address in a new tab
    term.open(containerRef.current);
    fit.fit();

    let ws: WebSocket | null = null;
    let left = false;
    let opened = false;
    let messages = 0;
    let refused = false;

    const send = (data: string) => { if (ws?.readyState === WebSocket.OPEN) ws.send(data); };
    const sendResize = () => send(JSON.stringify({ type: "resize", cols: term.cols, rows: term.rows }));
    const ended = (reason: string) => { if (!left) { setStatus("disconnected"); setLost(reason); } };

    setStatus("connecting…");
    void getFreshToken().catch(() => null).then((token) => {
      if (left) return;
      if (!token) { ended("Your sign-in couldn't be checked. Sign in and try again."); return; }
      ws = new WebSocket(proxyUrl("terminal-proxy", id, login, token));
      ws.binaryType = "arraybuffer";
      ws.onopen = () => { opened = true; setStatus("connected"); fit.fit(); sendResize(); term.focus(); };
      ws.onmessage = (e) => {
        const output = typeof e.data === "string" ? e.data : new Uint8Array(e.data as ArrayBuffer);
        if (++messages === 2) {
          refused = (typeof output === "string" ? output : new TextDecoder().decode(output)).startsWith(REFUSED);
        }
        if (!refused) term.write(output);
      };
      ws.onclose = () => {
        if (left) return;
        if (refused) { // back to the form, without the wrong password
          setStatus("disconnected"); setLost(WRONG_LOGIN); setLive(false);
          setLogin({ ...login, password: "" });
          return;
        }
        // The node writes any other reason into the terminal.
        ended(opened ? "The connection to the VM has ended." : "Couldn't connect to the VM. Check that it is running.");
      };
    });

    const dataSub = term.onData(send);
    const onWinResize = () => { fit.fit(); sendResize(); };
    window.addEventListener("resize", onWinResize);

    return () => {
      left = true;
      window.removeEventListener("resize", onWinResize);
      dataSub.dispose();
      ws?.close();
      term.dispose();
    };
  }, [live, id, login, getFreshToken]);

  return (
    <div style={{ display: "flex", flexDirection: "column", height: "100dvh", padding: "var(--space-3)", gap: "var(--space-2)", boxSizing: "border-box" }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline" }}>
        <h1 style={{ margin: 0, fontSize: "var(--text-lg)" }}>Terminal</h1>
        <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", fontFamily: "var(--font-mono)" }}>{status}</span>
      </div>

      {lost && <Disconnected reason={lost} onReconnect={live ? () => { setLost(null); setStatus(""); setLive(false); } : undefined} />}
      {live
        ? <div ref={containerRef} style={{ flex: 1, minHeight: 0, background: "#0b0f14", borderRadius: "var(--radius-sm)", padding: 8 }} />
        : <ConnectForm via="SSH" last={login} onConnect={(l) => { setLost(null); setLogin(l); setLive(true); }} />}
    </div>
  );
}
