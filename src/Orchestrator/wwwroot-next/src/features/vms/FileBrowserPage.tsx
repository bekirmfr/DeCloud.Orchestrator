import { useEffect, useRef, useState, type CSSProperties } from "react";
import { useParams } from "react-router-dom";
import { MOBILE_QUERY, useMediaQuery } from "../../app/useMediaQuery";
import { useAuth } from "../../auth/AuthProvider";
import { ConnectForm, Disconnected, type Login } from "./ConnectForm";
import { openFileConnection, WRONG_LOGIN } from "./fileConnection";
import { formatSize } from "./fileFormat";
import type { FileSession } from "./fileSession";
import { TransferPanel } from "./TransferPanel";
import { isOpen, TransferQueue, type Transfer } from "./transferQueue";
import { joinPath, pickedFromDrop, pickedFromInput, planUpload, type Picked, type UploadPlan } from "./uploadPlan";

// Phase 3 tail · full-page in-app file browser (new tab), a faithful rebuild of
// the legacy file-browser.html: toolbar + breadcrumb, a columned file list with
// single-click select / double-click open / right-click (or "⋯") menu, a toggleable
// transfer panel (see transferQueue.ts), and modal dialogs.
// On a phone, size and date fold under the name, and one tap opens a folder or a
// file's menu, because double-click and right-click don't exist there.
// Transport: WebSocket through the orchestrator proxy —
// /api/sftp-proxy/{vmId}?user=&password=&token= (password path, proven), see
// fileConnection.ts and fileSession.ts.

const MAX_UPLOAD = 500 * 1024 * 1024; // the node's limit
/** The node's temporary file while an upload runs (SftpUpload.cs). */
const UNFINISHED = /^\.decloud-upload-[0-9a-f]{8}$/;

interface Entry { name: string; path: string; size: number; isDirectory: boolean; modified?: string | number; permissions?: string }

const fmtDate = (m?: string | number) => {
  if (!m) return "";
  const d = new Date(typeof m === "number" ? (m < 1e12 ? m * 1000 : m) : m);
  return isNaN(d.getTime()) ? String(m) : d.toLocaleString();
};
const parentOf = (p: string) => { const t = p.replace(/\/+$/, ""); const i = t.lastIndexOf("/"); return i <= 0 ? "/" : t.slice(0, i); };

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

  const [question, setQuestion] = useState<UploadPlan | null>(null); // files that would be replaced

  const sessionRef = useRef<FileSession | null>(null);
  const pathRef = useRef("/root");
  const fileInputRef = useRef<HTMLInputElement>(null);
  const folderInputRef = useRef<HTMLInputElement | null>(null);
  const loginRef = useRef<Login | null>(null);
  const queueRef = useRef<TransferQueue | null>(null);
  const refreshTimer = useRef<number>();
  const laterTimer = useRef<number>();

  const setPath = (p: string) => { pathRef.current = p; setPathState(p); };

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

  /** After a transfer: the open folder again, once for many files, without touching the selection. */
  const refreshSoon = () => {
    window.clearTimeout(refreshTimer.current);
    refreshTimer.current = window.setTimeout(() => {
      const folder = pathRef.current;
      sessionRef.current?.request({ type: "list", path: folder })
        .then((r) => { if (pathRef.current === folder) setFiles((r.files as Entry[]) ?? []); })
        .catch(() => { /* a lost connection is shown by itself */ });
    }, 400);
  };

  useEffect(() => {
    if (!live || !login) return;
    let connected = false;
    setStatus("connecting…");
    const connection = openFileConnection(id, login, getFreshToken, (why) => {
      sessionRef.current = null;
      setStatus("disconnected");
      setLost(why);
      if (connected) return;
      // Never got in: back to the form, without a wrong password.
      setLive(false);
      if (why === WRONG_LOGIN) setLogin({ ...login, password: "" });
    });
    connection.ready.then((session) => {
      connected = true; sessionRef.current = session; loginRef.current = login;
      setStatus("connected"); void list(pathRef.current);
    }, () => { /* shown above */ });
    return () => { sessionRef.current = null; connection.close(); };
    // `list` only reads refs; adding it would reconnect on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [live, id, login, getFreshToken]);

  // The queue outlives a lost browsing connection, but not the page.
  useEffect(() => {
    let timer: number | undefined;
    let latest: Transfer[] = [];
    // Progress comes many times a second; the screen needs it five times.
    const show = (all: Transfer[]) => {
      latest = all;
      timer ??= window.setTimeout(() => { timer = undefined; setTransfers(latest); }, 200);
    };
    const queue = new TransferQueue(() => openFileConnection(id, loginRef.current!, getFreshToken), show,
      (t) => {
        if (t.type !== "upload") return;
        refreshSoon();
        // The node removes an unfinished upload once it notices, a few seconds later on a slow connection.
        if (t.state !== "done") { window.clearTimeout(laterTimer.current); laterTimer.current = window.setTimeout(refreshSoon, 8000); }
      });
    queueRef.current = queue;
    return () => { queue.cancelAll(); window.clearTimeout(timer); window.clearTimeout(refreshTimer.current); window.clearTimeout(laterTimer.current); };
  }, [id, getFreshToken]);

  const running = transfers.some(isOpen);
  useEffect(() => {
    if (!running) return;
    const warn = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ""; }; // the browser words the question
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [running]);

  function saveBlob(data: Blob, fileName: string) {
    const url = URL.createObjectURL(data);
    const a = document.createElement("a"); a.href = url; a.download = fileName;
    document.body.appendChild(a); a.click(); document.body.removeChild(a); URL.revokeObjectURL(url);
  }

  function download(entry: Entry) {
    setShowTransfers(true);
    queueRef.current?.add([{
      type: "download", name: entry.name, path: entry.path, size: entry.size,
      work: async (s, progress) => { const { data, fileName } = await s.download(entry.path, progress); saveBlob(data, fileName); },
    }]);
  }

  /** Looks what is there first, and asks before anything is replaced. */
  const upload = (picking: Picked | Promise<Picked>) => run(async (s) => {
    const folder = pathRef.current;
    const plan = await planUpload(s, folder, await picking, queueRef.current?.uploading() ?? []);
    if (plan.files.some((f) => f.exists)) setQuestion(plan);
    else await startUpload(s, plan);
  });
  async function startUpload(s: FileSession, plan: UploadPlan) {
    for (const folder of plan.newFolders) await s.request({ type: "mkdir", path: folder });
    if (plan.newFolders.length > 0) refreshSoon();

    const tooLarge = plan.files.filter((f) => f.file.size > MAX_UPLOAD).map((f) => f.file.name);
    if (tooLarge.length > 0) setProblem(`Not uploaded, larger than 500 MB: ${tooLarge.join(", ")}`);
    const files = plan.files.filter((f) => f.file.size <= MAX_UPLOAD);
    if (files.length === 0) return;
    setShowTransfers(true);
    queueRef.current?.add(files.map(({ file, path: to }) => ({
      type: "upload" as const, name: file.name, path: to, size: file.size, work: (session, progress) => session.upload(file, to, progress),
    })));
  }
  function answerQuestion(replace: boolean) {
    const plan = question;
    setQuestion(null);
    if (plan) void run((s) => startUpload(s, replace ? plan : { ...plan, files: plan.files.filter((f) => !f.exists) }));
  }
  function openItem(entry: Entry) { if (entry.isDirectory) void list(entry.path); else download(entry); }
  function submitModal() {
    if (!modal) return;
    const name = modal.value.trim();
    if (modal.kind === "newfolder" && name && !name.includes("/")) void change({ type: "mkdir", path: joinPath(path, name) });
    else if (modal.kind === "rename" && modal.entry && name && !name.includes("/")) void change({ type: "rename", path: modal.entry.path, newPath: joinPath(parentOf(modal.entry.path), name) });
    else if (modal.kind === "delete" && modal.entry) void change({ type: "delete", path: modal.entry.path });
    setModal(null);
  }

  const sorted = [...files].sort((a, b) => (a.isDirectory === b.isDirectory ? a.name.localeCompare(b.name) : a.isDirectory ? -1 : 1));
  const crumbs = path === "/" ? [""] : path.split("/");

  const tbtn: CSSProperties = { fontSize: "var(--text-sm)" };
  const col: CSSProperties = { padding: "6px 10px", fontSize: "var(--text-sm)", borderBottom: "1px solid var(--border-subtle)", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" };
  const gridCols = mobile ? "minmax(0,1fr) 48px" : "minmax(160px,1fr) 90px 160px 110px 44px";
  const unfinished = (entry: Entry) => UNFINISHED.test(entry.name) && <span style={{ color: "var(--text-secondary)" }}> (unfinished upload)</span>;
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
            <button className="btn-primary" style={tbtn} onClick={() => fileInputRef.current?.click()}>⬆ Upload files</button>
            <input ref={fileInputRef} type="file" multiple style={{ display: "none" }}
              onChange={(e) => { if (e.target.files?.length) void upload(pickedFromInput(e.target.files)); e.target.value = ""; }} />
            {/* Phones can't choose a folder. */}
            {!mobile && <button className="btn-ghost" style={tbtn} onClick={() => folderInputRef.current?.click()}>⬆ Upload folder</button>}
            <input ref={(el) => { folderInputRef.current = el; el?.setAttribute("webkitdirectory", ""); }} type="file" style={{ display: "none" }}
              onChange={(e) => { if (e.target.files?.length) void upload(pickedFromInput(e.target.files)); e.target.value = ""; }} />
            <button className="btn-ghost" style={tbtn} onClick={() => setModal({ kind: "newfolder", value: "" })}>+ New folder</button>
            <button className="btn-ghost" style={tbtn} onClick={() => setShowTransfers((s) => !s)}>
              Transfers{running ? ` (${transfers.filter(isOpen).length})` : ""}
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
              onDrop={(e) => { e.preventDefault(); void upload(pickedFromDrop(e.dataTransfer)); }}>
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
                        {entry.isDirectory ? "📁" : "📄"}&nbsp; {entry.name}{unfinished(entry)}
                        <span style={{ display: "block", marginTop: 2, fontSize: "var(--text-xs)", color: "var(--text-secondary)" }}>
                          {[entry.isDirectory ? "" : formatSize(entry.size), fmtDate(entry.modified)].filter(Boolean).join(" · ")}
                        </span>
                      </span>
                    ) : (<>
                    <span style={{ ...col }}>{entry.isDirectory ? "📁" : "📄"}&nbsp; {entry.name}{unfinished(entry)}</span>
                    <span style={{ ...col, textAlign: "right", fontFamily: "var(--font-mono)", color: "var(--text-secondary)" }}>{entry.isDirectory ? "--" : formatSize(entry.size)}</span>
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
              <TransferPanel transfers={transfers} mobile={mobile} onCancel={(t) => queueRef.current?.cancel(t)}
                onCancelAll={() => queueRef.current?.cancelAll()} onClear={() => queueRef.current?.clear()} />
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

      {question && <ReplaceDialog plan={question} onAnswer={answerQuestion} onCancel={() => setQuestion(null)} />}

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

function ReplaceDialog({ plan, onAnswer, onCancel }: { plan: UploadPlan; onAnswer: (replace: boolean) => void; onCancel: () => void }) {
  const existing = plan.files.filter((f) => f.exists);
  return (
    <div className="dialog-overlay" style={{ display: "grid", placeItems: "center", zIndex: 60 }} onClick={onCancel}>
      <div role="dialog" aria-modal="true" aria-labelledby="replace-title" className="dialog-content" style={{ position: "static", transform: "none", maxWidth: 420 }} onClick={(e) => e.stopPropagation()}>
        <h2 id="replace-title" style={{ fontFamily: "var(--font-display)", fontWeight: 600, margin: 0 }}>
          {existing.length === 1 ? "Replace this file?" : `Replace ${existing.length} files?`}
        </h2>
        <p style={{ margin: 0, color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Already in the VM. Replacing can’t be undone.</p>
        <ul style={{ margin: 0, paddingLeft: "var(--space-4)", fontSize: "var(--text-sm)", overflowWrap: "anywhere" }}>
          {existing.slice(0, 5).map((f) => <li key={f.path}>{f.path}</li>)}
          {existing.length > 5 && <li>and {existing.length - 5} more</li>}
        </ul>
        <div style={{ display: "flex", gap: 8, justifyContent: "flex-end" }}>
          <button className="btn-ghost" autoFocus style={{ marginRight: "auto" }} onClick={onCancel}>Cancel</button>
          {existing.length < plan.files.length && <button className="btn-ghost" onClick={() => onAnswer(false)}>Skip existing</button>}
          <button className="btn-primary" style={{ background: "var(--danger)" }} onClick={() => onAnswer(true)}>Replace</button>
        </div>
      </div>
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
