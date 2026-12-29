import { useState } from "react";
import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import { activityTone, inLocalTime, shortTime } from "../vms/vmActivity";
import { unreadLabel, useNotices, useReadNotices, type Notice } from "./useNotices";
import "./notices.css";

/** The bell in the top bar. Opening it marks what it shows as read. */
export function NoticeBell() {
  const { api } = useAuth();
  const { data, isError } = useNotices(api);
  const read = useReadNotices(api);
  const [open, setOpen] = useState(false);
  // Opening sets the count to zero, so how many were new is kept until the next time.
  const [fresh, setFresh] = useState(0);
  const unread = data?.unread ?? 0;

  const toggle = () => {
    const newest = data?.items[0];
    if (!open) {
      setFresh(unread);
      if (newest && unread > 0) read.mutate(newest.createdAt);
    }
    setOpen(!open);
  };

  return (
    <div className="notice-place">
      <button className="notice-bell" onClick={toggle} aria-expanded={open}
        aria-label={unread > 0 ? `Notices, ${unread} new` : "Notices"}>
        <svg aria-hidden width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
          <path d="M6 9a6 6 0 0 1 12 0c0 6 2.5 7 2.5 7h-17S6 15 6 9" /><path d="M10 20a2.2 2.2 0 0 0 4 0" />
        </svg>
        {unread > 0 && <span aria-hidden className="notice-count">{unreadLabel(unread)}</span>}
      </button>
      {open && (
        <>
          <div onClick={() => setOpen(false)} style={{ position: "fixed", inset: 0, zIndex: 40 }} />
          <section className="notice-panel" aria-label="Notices">
            <h2 className="card-title">Notices</h2>
            <NoticeList items={data?.items} failed={isError} fresh={fresh} onFollow={() => setOpen(false)} />
          </section>
        </>
      )}
    </div>
  );
}

export function NoticeList({ items, failed, fresh, onFollow }: { items?: Notice[]; failed: boolean; fresh: number; onFollow: () => void }) {
  if (!items?.length)
    return (
      <p className="muted" style={{ padding: "2px 10px 8px", fontSize: "var(--text-sm)" }}>
        {items ? "Nothing yet. Low credit, moved VMs and nodes that go offline show up here."
          : failed ? "Couldn't load your notices." : "Loading…"}
      </p>
    );
  return (
    <ul>
      {items.map((n, i) => (
        <li key={n.id}>
          <Link className={`notice ${activityTone(n.level)}${i < fresh ? " new" : ""}`} to={n.link} onClick={onFollow}>
            {inLocalTime(n.text)}
            <time dateTime={n.createdAt} title={new Date(n.createdAt).toLocaleString()}>{shortTime(n.createdAt)}</time>
          </Link>
        </li>
      ))}
    </ul>
  );
}
