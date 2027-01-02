import { useState, type CSSProperties, type MouseEvent, type ReactNode } from "react";
import { Link } from "react-router-dom";
import * as Dialog from "@radix-ui/react-dialog";
import { GITHUB_MARK } from "../profile/ProviderLogo";
import "./deployChooser.css";

// "Deploy" first asks where the workload comes from: an empty VM, a marketplace template
// or a Git repository. DeployLink asks in a window over the page; /deploy shows the same
// choices as a page, for a new tab or a saved link.

const LINES = { fill: "none", stroke: "currentColor", strokeWidth: 1.8, strokeLinecap: "round", strokeLinejoin: "round" } as const;

interface Source {
  icon: ReactNode;
  title: string;
  blurb: string;
  to: string;
  cta: string;
}

const SOURCES: Source[] = [
  {
    icon: <g {...LINES}><rect x="3" y="4" width="18" height="16" rx="2.5" /><path d="m7 9 3 3-3 3M13 15h4" /></g>,
    title: "Empty workload",
    blurb: "A blank General Purpose VM. SSH in and run whatever you like.",
    to: "/marketplace/platform-general/deploy",
    cta: "Configure & deploy",
  },
  {
    icon: <g {...LINES}><rect x="4" y="4" width="6.5" height="6.5" rx="1.5" /><rect x="13.5" y="4" width="6.5" height="6.5" rx="1.5" /><rect x="4" y="13.5" width="6.5" height="6.5" rx="1.5" /><path d="M16.75 13.5v6.5M13.5 16.75h6.5" /></g>,
    title: "From marketplace",
    blurb: "A ready-to-run template: databases, AI, game servers and more.",
    to: "/marketplace",
    cta: "Browse templates",
  },
  {
    icon: <g transform="translate(3 3) scale(1.125)"><path fill="currentColor" d={GITHUB_MARK} /></g>,
    title: "From GitHub",
    blurb: "Point at a repository and its port. DeCloud builds your code and runs it.",
    to: "/deploy/repository",
    cta: "Deploy a repo",
  },
];

/** The choices. A node that the customer already picked goes along with each. */
export function DeployChoices({ node, onChoose }: { node?: string | null; onChoose?: () => void }) {
  const q = node ? `?node=${encodeURIComponent(node)}` : "";
  return (
    <div className="deploy-choices">
      {SOURCES.map((s) => (
        <Link key={s.title} to={`${s.to}${q}`} className="card" onClick={onChoose}>
          <span className="tile"><svg viewBox="0 0 24 24" width="22" height="22" aria-hidden>{s.icon}</svg></span>
          <strong>{s.title}</strong>
          <p>{s.blurb}</p>
          <span className="cta">{s.cta} →</span>
        </Link>
      ))}
    </div>
  );
}

/** A link to /deploy whose plain click opens the choices over the page instead. */
export function DeployLink({ node, children, className, style }: {
  node?: string; children: string; className?: string; style?: CSSProperties;
}) {
  const [open, setOpen] = useState(false);
  const ask = (e: MouseEvent) => {
    if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return; // a new tab or window
    e.preventDefault();
    setOpen(true);
  };
  return (
    <>
      <Link to={node ? `/deploy?node=${encodeURIComponent(node)}` : "/deploy"} className={className} style={style}
        aria-haspopup="dialog" onClick={ask}>{children}</Link>
      <Dialog.Root open={open} onOpenChange={setOpen}>
        <Dialog.Portal>
          <Dialog.Overlay className="dialog-overlay" />
          <Dialog.Content className="dialog-content deploy-window">
            <div className="deploy-window-head">
              <Dialog.Title>{node ? "Deploy here" : "Deploy"}</Dialog.Title>
              <Dialog.Close className="deploy-window-close" aria-label="Close"><svg viewBox="0 0 24 24" width="18" height="18" aria-hidden {...LINES}><path d="M6 6l12 12M18 6 6 18" /></svg></Dialog.Close>
            </div>
            <Dialog.Description>Choose where your workload comes from.</Dialog.Description>
            <DeployChoices node={node} onChoose={() => setOpen(false)} />
          </Dialog.Content>
        </Dialog.Portal>
      </Dialog.Root>
    </>
  );
}
