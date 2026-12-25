import { useEffect, useRef, useState, type CSSProperties } from "react";
import { useParams } from "react-router-dom";
import { MOBILE_QUERY, useMediaQuery } from "../../app/useMediaQuery";
import { useAuth } from "../../auth/AuthProvider";
import { ConnectForm, Disconnected, type Login } from "./ConnectForm";
import { FileSession, type Reply } from "./fileSession";
import { proxyUrl } from "./proxyUrl";

// Phase 3 tail · full-page in-app file browser (new tab), a faithful rebuild of
// the legacy file-browser.html: toolbar + breadcrumb, a columned file list with
// single-click select / double-click open / right-click (or "⋯") menu, a toggleable
// transfer panel with per-file progress (concurrent up+down), and modal dialogs.
// On a phone, size and date fold under the name, and one tap opens a folder or a
// file's menu, because double-click and right-click don't exist there.
// Transport: WebSocket through the orchestrator proxy —
// /api/sftp-proxy/{vmId}?user=&password=&token= (password path, proven). JSON
// protocol, see fileSession.ts.

interface Entry { name: string; path: string; size: number; isDirectory: boolean; modified?: string | number; permissions?: string }
interface Transfer { id: string; type: "download" | "upload"; name: string; size: number; done: number; state: "active" | "done" | "error"; error?: string }

const fmtSize = (n: number) => {
  if (!n && n !== 0) return "";
  if (n < 1024) return `${n} B`;
  if (n < 1024 ** 2) return `${(n / 1024).toFixed(1)} KB`;
  if (n < 1024 ** 3) return `${(n / 1024 ** 2).toFixed(1)} MB`;
  return `${(n / 1024 ** 3).toFixed(1)} GB`;
};
const fmtDate = (m?: string | number) => {
  if (!m) return "";
  const d = new Date(typeof m === "number" ? (m < 1e12 ? m * 1000 : m) : m);
  return isNaN(d.getTime()) ? String(m) : d.toLocaleString();
};
const parentOf = (p: string) => { const t = p.replace(/\/+$/, ""); const i = t.lastIndexOf("/"); return i <= 0 ? "/" : t.slice(0, i); };
const join = (dir: string, name: string) => `${dir}/${name}`.replace(/\/+/g, "/");
const rid = () => Math.random().toString(36).slice(2, 9);

export function FileBrowserPage() {
  const { id = "" } = useParams();
  const mobile = useMediaQuery(MOBILE_QUERY);
  const { getFreshToken } = useAuth();
  const [login, setLogin] = useState<Login | null>(null);
  const [live, setLive] = useState(false);
  const [lost, setLost] = useState<string | null>(null);     // why the connection ended
  const [problem, setProblem] = useState<string | null>(null); // the last thing that was refused
  const [status, setStatus] = useState("");
  const [path, setPathState] = useState("/root");
  const [files, setFiles] = useState<Entry[]>([]);
  const [selected, setSelected] = useState<string | null>(null);
  const [ctx, setCtx] = useState<{ x: number; y: number; entry: Entry } | null>(null);
  const [transfers, setTransfers] = useState<Transfer[]>([]);
  const [showTransfers, setShowTransfers] = useState(false);
  const [modal, setModal] = useState<{ kind: "newfolder" | "rename" | "delete"; entry?: Entry; value: string } | null>(null);

  const sessionRef = useRef<FileSession | null>(null);
  const pathRef = useRef("/root");
  const fileInputRef = useRef<HTMLInputElement>(null);

  const setPath = (p: string) => { pathRef.current = p; setPathState(p); };
  const patchTransfer = (tid: string, patch: Partial<Transfer>) => setTransfers((prev) => prev.map((t) => (t.id === tid ? { ...t, ...patch } : t)));

  /** Run something on the VM; a refusal is shown with the node's reason. */
  const run = async (action: (s: FileSession) => Promise<unknown>) => {
    const session = sessionRef.current;
    if (!session) return;
    setProblem(null);
    try { await action(session); }
    catch (e) { if (sessionRef.current === session) setProblem((e as Error).message); }
  };
  const list = (p: string) => run(async (s) => {
    setSelected(null);
    const r = await s.request({ type: "list", path: p });
    setPath(r.path ?? p);
    setFiles((r.files as Entry[]) ?? []);
  });
  /** Change something, then show the folder as it is now. */
  const change = (cmd: Record<string, unknown>) => run(async (s) => { await s.request(cmd); await list(pathRef.current); });

  useEffect(() => {
    if (!live || !login) return;
    let ws: WebSocket | null = null;
    let left = false;
    let connected = false;
    let reason = "";
    const session = new FileSession((cmd) => ws?.send(JSON.stringify(cmd)));

    const ended = (why: string) => {
      session.close(why);
      if (left) return;
      sessionRef.current = null;
      setStatus("disconnected");
      setLost(why);
      // Never got in, such as after a wrong password: back to the form.
      if (!connected) setLive(false);
    };

    setStatus("connecting…");
    void getFreshToken().catch(() => null).then((token) => {
      if (left) return;
      if (!token) { ended("Your sign-in couldn't be checked. Sign in and try again."); return; }
      ws = new WebSocket(proxyUrl("sftp-proxy", id, login, token));
      ws.onmessage = (e) => {
        let r: Reply;
        try { r = JSON.parse(e.data as string) as Reply; } catch { return; }
        if (r.type === "connected") {
          connected = true; sessionRef.current = session;
          setStatus("connected"); void list(pathRef.current);
        } else if (r.errorCode === "SESSION_ERROR") reason = r.message ?? ""; // the node closes after this
        else session.receive(r);
      };
      ws.onclose = () => ended(reason || (connected ? "The connection to the VM was lost." : "Couldn't connect to the VM. Check that it is running."));
    });

    return () => { left = true; sessionRef.current = null; ws?.close(); session.close("Closed."); };
    // `list` only reads refs; adding it would reconnect on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [live, id, login, getFreshToken]);

  function saveBlob(data: Blob, fileName: string) {
    const url = URL.createObjectURL(data);
    const a = document.createElement("a"); a.href = url; a.download = fileName;
    document.body.appendChild(a); a.click(); document.body.removeChild(a); URL.revokeObjectURL(url);
  }

  async function transfer(type: Transfer["type"], name: string, size: number, work: (s: FileSession, progress: (bytes: number) => void) => Promise<void>) {
    const session = sessionRef.current;
    if (!session) return;
    const tid = rid();
    setTransfers((p) => [...p, { id: tid, type, name, size, done: 0, state: "active" }]);
    setShowTransfers(true);
    try {
      await work(session, (done) => patchTransfer(tid, { done }));
      patchTransfer(tid, { state: "done" });
    } catch (e) {
      patchTransfer(tid, { state: "error", error: (e as Error).message });
    }
  }
  const download = (entry: Entry) => transfer("download", entry.name, entry.size, async (s, progress) => {
    const { data, fileName } = await s.download(entry.path, progress);
    saveBlob(data, fileName);
  });
  function startUpload(file: File) {
    if (file.size > 500 * 1024 * 1024) { setProblem(`${file.name} is too large (max 500 MB).`); return; }
    const folder = path;
    void transfer("upload", file.name, file.size, async (s, progress) => {
      await s.upload(file, join(folder, file.name), progress);
      if (pathRef.current === folder) void list(folder);
    });
  }
  function openItem(entry: Entry) { if (entry.isDirectory) void list(entry.path); else void download(entry); }
  function submitModal() {
    if (!modal) return;
    const name = modal.value.trim();
    if (modal.kind === "newfolder" && name && !name.includes("/")) void change({ type: "mkdir", path: join(path, name) });
    else if (modal.kind === "rename" && modal.entry && name && !name.includes("/")) void change({ type: "rename", path: modal.entry.path, newPath: join(parentOf(modal.entry.path), name) });
    else if (modal.kind === "delete" && modal.entry) void change({ type: "delete", path: modal.entry.path });
    setModal(null);
  }

  const sorted = [...files].sort((a, b) => (a.isDirectory === b.isDirectory ? a.name.localeCompare(b.name) : a.isDirectory ? -1 : 1));
  const crumbs = path === "/" ? [""] : path.split("/");

  const tbtn: CSSProperties = { fontSize: "var(--text-sm)" };
  const col: CSSProperties = { padding: "6px 10px", fontSize: "var(--text-sm)", borderBottom: "1px solid var(--border-subtle)", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" };
  const gridCols = mobile ? "minmax(0,1fr) 48px" : "minmax(160px,1fr) 90px 160px 110px 44px";
  const openMenu = (x: number, y: number, entry: Entry) => {
    setSelected(entry.path);
    // Keep the whole menu on screen.
    setCtx({ x: Math.max(8, Math.min(x, window.innerWidth - 170)), y: Math.max(8, Math.min(y, window.innerHeight - 160)), entry });
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", height: "100dvh", padding: "var(--space-3)", gap: "var(--space-2)", boxSizing: "border-box" }}
      onClick={() => ctx && setCtx(null)}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline" }}>
        <h1 style={{ margin: 0, fontSize: "var(--text-lg)" }}>Files</h1>
        <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)", fontFamily: "var(--font-mono)" }}>{status}</span>
      </div>

      {lost && <Disconnected reason={lost} onReconnect={live ? () => { setLost(null); setStatus(""); setLive(false); } : undefined} />}

      {!live ? (
        <ConnectForm via="SFTP" last={login} onConnect={(l) => { setLost(null); setProblem(null); setLogin(l); setLive(true); }} />
      ) : (
        <>
          {/* Toolbar */}
          <div style={{ display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap" }}>
            <button className="btn-ghost" style={tbtn} onClick={() => list(parentOf(path))} disabled={path === "/"}>↑ Up</button>
            <button className="btn-ghost" style={tbtn} onClick={() => list(path)}>↻ Refresh</button>
            <button className="btn-primary" style={tbtn} onClick={() => fileInputRef.current?.click()}>⬆ Upload</button>
            <input ref={fileInputRef} type="file" multiple style={{ display: "none" }}
              onChange={(e) => { for (const f of Array.from(e.target.files ?? [])) startUpload(f); e.target.value = ""; }} />
            <button className="btn-ghost" style={tbtn} onClick={() => setModal({ kind: "newfolder", value: "" })}>+ New folder</button>
            <button className="btn-ghost" style={tbtn} onClick={() => setShowTransfers((s) => !s)}>
              Transfers{transfers.some((t) => t.state === "active") ? ` (${transfers.filter((t) => t.state === "active").length})` : ""}
            </button>
          </div>

          {problem && !lost && <div role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{problem}</div>}

          {/* Breadcrumb */}
          <div style={{ display: "flex", gap: 4, alignItems: "center", flexWrap: "wrap", fontFamily: "var(--font-mono)", fontSize: "var(--text-sm)" }}>
            {crumbs.map((seg, i) => {
              const target = i === 0 ? "/" : crumbs.slice(0, i + 1).join("/");
              return (
                <span key={i}>
                  {i > 0 && <span style={{ color: "var(--text-tertiary)" }}> / </span>}
                  <button className="btn-ghost" style={{ fontSize: "var(--text-sm)", padding: "0 4px" }} onClick={() => list(target || "/")}>{seg || "root"}</button>
                </span>
              );
            })}
          </div>

          <div style={{ display: "flex", flexDirection: mobile ? "column" : "row", gap: "var(--space-2)", flex: 1, minHeight: 0 }}>
            {/* File list */}
            <div style={{ flex: 1, minHeight: 0, minWidth: 0, display: "flex", flexDirection: "column", border: "1px solid var(--border)", borderRadius: "var(--radius-sm)", overflow: "hidden" }}
              onDragOver={(e) => e.preventDefault()}
              onDrop={(e) => { e.preventDefault(); for (const f of Array.from(e.dataTransfer.files)) startUpload(f); }}>
              <div style={{ display: "grid", gridTemplateColumns: gridCols, background: "var(--surface-1)", color: "var(--text-secondary)", fontSize: "var(--text-xs)", fontWeight: "var(--fw-medium)" }}>
                <span style={{ padding: "6px 10px" }}>Name</span>
                {!mobile && <><span style={{ padding: "6px 10px", textAlign: "right" }}>Size</span><span style={{ padding: "6px 10px" }}>Modified</span><span style={{ padding: "6px 10px" }}>Perms</span></>}
                <span />
              </div>
              <div style={{ overflow: "auto", flex: 1 }}>
                {sorted.map((entry) => (
                  <div key={entry.path}
                    style={{ display: "grid", gridTemplateColumns: gridCols, cursor: "pointer", background: selected === entry.path ? "var(--surface-2)" : undefined }}
                    onClick={(e) => {
                      if (!mobile) { setSelected(entry.path); return; }
                      if (entry.isDirectory) { list(entry.path); return; }
                      e.stopPropagation();       // the page closes the menu on click
                      openMenu(e.clientX, e.clientY, entry);
                    }}
                    onDoubleClick={() => { if (!mobile) openItem(entry); }}
                    onContextMenu={(e) => { e.preventDefault(); openMenu(e.clientX, e.clientY, entry); }}>
                    {mobile ? (
                      <span style={{ ...col, padding: "10px", whiteSpace: "normal", overflowWrap: "anywhere" }}>
                        {entry.isDirectory ? "📁" : "📄"}&nbsp; {entry.name}
                        <span style={{ display: "block", marginTop: 2, fontSize: "var(--text-xs)", color: "var(--text-secondary)" }}>
                          {[entry.isDirectory ? "" : fmtSize(entry.size), fmtDate(entry.modified)].filter(Boolean).join(" · ")}
                        </span>
                      </span>
                    ) : (<>
                    <span style={{ ...col }}>{entry.isDirectory ? "📁" : "📄"}&nbsp; {entry.name}</span>
                    <span style={{ ...col, textAlign: "right", fontFamily: "var(--font-mono)", color: "var(--text-secondary)" }}>{entry.isDirectory ? "--" : fmtSize(entry.size)}</span>
                    <span style={{ ...col, color: "var(--text-secondary)" }}>{fmtDate(entry.modified)}</span>
                    <span style={{ ...col, fontFamily: "var(--font-mono)", color: "var(--text-tertiary)" }}>{entry.permissions ?? ""}</span>
                    </>)}
                    <span style={{ borderBottom: "1px solid var(--border-subtle)", display: "grid" }}>
                      <button className="btn-ghost" aria-label={`Actions for ${entry.name}`} aria-haspopup="menu"
                        style={{ border: 0, padding: 0, minHeight: mobile ? 44 : undefined }}
                        onDoubleClick={(e) => e.stopPropagation()}
                        onClick={(e) => { e.stopPropagation(); const r = e.currentTarget.getBoundingClientRect(); openMenu(r.right - 160, r.bottom, entry); }}>⋯</button>
                    </span>
                  </div>
                ))}
                {sorted.length === 0 && <div style={{ padding: "var(--space-4)", color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>This folder is empty.</div>}
              </div>
            </div>

            {/* Transfer panel */}
            {showTransfers && (
              <aside style={{ ...(mobile ? { maxHeight: "40%" } : { width: 280 }), flex: "none", border: "1px solid var(--border)", borderRadius: "var(--radius-sm)", display: "flex", flexDirection: "column", overflow: "hidden" }}>
                <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", padding: "6px 10px", background: "var(--surface-1)", fontSize: "var(--text-sm)", fontWeight: "var(--fw-medium)" }}>
                  <span>Transfers</span>
                  <button className="btn-ghost" style={{ fontSize: "var(--text-xs)" }} onClick={() => setTransfers((p) => p.filter((t) => t.state === "active"))}>Clear done</button>
                </div>
                <div style={{ overflow: "auto", flex: 1, padding: "var(--space-2)", display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
                  {transfers.length === 0 && <span style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>No transfers.</span>}
                  {transfers.map((t) => {
                    const pct = t.state === "done" ? 100 : t.size > 0 ? Math.min(100, Math.round((t.done / t.size) * 100)) : 0;
                    return (
                      <div key={t.id} style={{ display: "flex", flexDirection: "column", gap: 3 }}>
                        <div style={{ display: "flex", justifyContent: "space-between", fontSize: "var(--text-xs)", gap: 6 }}>
                          <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{t.type === "upload" ? "⬆" : "⬇"} {t.name}</span>
                          <span style={{ color: "var(--text-secondary)", fontFamily: "var(--font-mono)" }}>{fmtSize(t.size)}</span>
                        </div>
                        <div style={{ height: 4, background: "var(--surface-2)", borderRadius: 2, overflow: "hidden" }}>
                          <div style={{ width: `${pct}%`, height: "100%", background: t.state === "error" ? "var(--danger)" : "var(--accent)" }} />
                        </div>
                        <span style={{ fontSize: "var(--text-xs)", color: "var(--text-secondary)" }}>{t.state === "done" ? "Done" : t.state === "error" ? `Failed: ${t.error}` : `${pct}%`}</span>
                      </div>
                    );
                  })}
                </div>
              </aside>
            )}
          </div>
        </>
      )}

      {/* Context menu */}
      {ctx && (
        <div style={{ position: "fixed", left: ctx.x, top: ctx.y, zIndex: 50, background: "var(--surface-1)", border: "1px solid var(--border)", borderRadius: "var(--radius-sm)", boxShadow: "0 8px 24px rgba(0,0,0,0.4)", minWidth: 150, padding: 4 }}>
          {!ctx.entry.isDirectory && <MenuItem label="Download" onClick={() => { download(ctx.entry); setCtx(null); }} />}
          <MenuItem label="Rename" onClick={() => { setModal({ kind: "rename", entry: ctx.entry, value: ctx.entry.name }); setCtx(null); }} />
          <MenuItem label="Delete" danger onClick={() => { setModal({ kind: "delete", entry: ctx.entry, value: "" }); setCtx(null); }} />
        </div>
      )}

      {/* Modal */}
      {modal && (
        <div className="dialog-overlay" style={{ display: "grid", placeItems: "center", zIndex: 60 }} onClick={() => setModal(null)}>
          <div className="dialog-content" style={{ position: "static", transform: "none", maxWidth: 360 }} onClick={(e) => e.stopPropagation()}>
            <h2 style={{ fontFamily: "var(--font-display)", fontWeight: 600, marginTop: 0 }}>
              {modal.kind === "newfolder" ? "New folder" : modal.kind === "rename" ? "Rename" : "Delete"}
            </h2>
            {modal.kind === "delete" ? (
              <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Delete <strong>{modal.entry?.name}</strong>? This can’t be undone.</p>
            ) : (
              <input autoFocus value={modal.value} onChange={(e) => setModal({ ...modal, value: e.target.value })}
                onKeyDown={(e) => { if (e.key === "Enter") submitModal(); }} style={{ width: "100%" }} />
            )}
            <div style={{ display: "flex", gap: 8, justifyContent: "flex-end", marginTop: "var(--space-3)" }}>
              <button className="btn-ghost" onClick={() => setModal(null)}>Cancel</button>
              <button className="btn-primary" style={modal.kind === "delete" ? { background: "var(--danger)" } : undefined} onClick={submitModal}>
                {modal.kind === "delete" ? "Delete" : "OK"}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}

function MenuItem({ label, onClick, danger }: { label: string; onClick: () => void; danger?: boolean }) {
  return (
    <button className="btn-ghost" onClick={onClick}
      style={{ display: "block", width: "100%", textAlign: "left", fontSize: "var(--text-sm)", color: danger ? "var(--danger)" : undefined, padding: "6px 10px" }}>
      {label}
    </button>
  );
}
