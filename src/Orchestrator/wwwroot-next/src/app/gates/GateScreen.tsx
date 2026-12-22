import type { ReactNode } from "react";

// The centred full-screen layout shared by the sign-in gates.
export function GateScreen({ title, children }: { title: string; children: ReactNode }) {
  return (
    <main className="gate">
      <a className="gate-brand" href="/">
        <span className="status-dot" style={{ background: "var(--accent)" }} aria-hidden="true" />
        DeCloud
      </a>
      <div className="card gate-card">
        <h1>{title}</h1>
        {children}
      </div>
      <nav className="gate-links" aria-label="More">
        <a href="/">About DeCloud</a>
        <a href="/tos.html">Terms of Service</a>
        <a href="/report.html">Report abuse</a>
      </nav>
    </main>
  );
}
