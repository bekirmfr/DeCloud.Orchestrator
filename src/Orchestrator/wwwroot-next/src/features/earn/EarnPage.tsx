import { useState, type FormEvent, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { useAuth } from "../../auth/AuthProvider";
import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";
import { ConnectButtons } from "../profile/ConnectedAccount";
import { providerName, useConnectedAccount } from "../profile/connectedAccount";
import { ProviderLogo } from "../profile/ProviderLogo";
import { inviteLink } from "./invite";
import { postUrl, useEarn, useSendClaim, type Claim, type Earn } from "./useEarn";
import "./earn.css";

const amount = (credits: number) => `${credits} credits`;

function Icon({ children }: { children: ReactNode }) {
  return (
    <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden>
      {children}
    </svg>
  );
}

const XLogo = (
  <svg width="17" height="17" viewBox="0 0 24 24" fill="currentColor" aria-hidden>
    <path d="M18.244 2.25h3.308l-7.227 8.26 8.502 11.24H16.17l-5.214-6.817L4.99 21.75H1.68l7.73-8.835L1.254 2.25H8.08l4.713 6.231zm-1.161 17.52h1.833L7.084 4.126H5.117z" />
  </svg>
);
const Friend = <Icon><circle cx="10" cy="8" r="4" /><path d="M3 20c0-3.6 3.1-6 7-6 1.4 0 2.7.3 3.8.9M18 14v6M15 17h6" /></Icon>;
const Pencil = <Icon><path d="M4 20l1-4.5L16.5 4a2.1 2.1 0 0 1 3 3L8 18.9z" /></Icon>;

function Row({ icon, title, text, credits, done, action, children }: {
  icon: ReactNode; title: string; text: ReactNode; credits: number | null; done?: boolean; action?: ReactNode; children?: ReactNode;
}) {
  return (
    <div className="earn-row">
      <span className="earn-icon">{icon}</span>
      <div className="earn-text"><strong>{title}</strong><p>{text}</p></div>
      <span className="earn-credits">{credits != null && amount(credits)}</span>
      <span className="earn-action">{done ? <span style={{ color: "var(--success)" }}>✓ Added</span> : action}</span>
      {children}
    </div>
  );
}

const CLAIMS = {
  Share: { icon: XLogo, title: "Share DeCloud on X", text: "Post it with your own link, then paste the address of your post here. We look at it first.", placeholder: "https://x.com/name/status/…", label: "Address of your post" },
  Content: { icon: Pencil, title: "Create content", text: "Write a guide or make a video about DeCloud. We look at it and approve it.", placeholder: "https://…", label: "Address of your content" },
};

function ClaimRow({ api, claim, code }: { api: Api; claim: Claim; code?: string }) {
  const { icon, title, text, placeholder, label } = CLAIMS[claim.kind];
  const send = useSendClaim(api, claim.kind);
  const [open, setOpen] = useState(false);
  const [url, setUrl] = useState("");
  const canSend = !!code && (!claim.status || claim.status === "Refused");

  function onSubmit(e: FormEvent) {
    e.preventDefault();
    send.mutate(url.trim(), { onSuccess: () => { setOpen(false); setUrl(""); } });
  }

  return (
    <Row
      icon={icon} title={title} credits={claim.credits} done={claim.status === "Approved"}
      text={claim.status === "Refused" ? <>We could not accept it: {claim.reason}</> : claim.status ? claim.url : text}
      action={claim.status === "Waiting" ? <span style={{ color: "var(--text-secondary)" }}>We're looking at it</span>
        : claim.kind === "Share"
          ? canSend && <a className="btn-ghost" href={postUrl(inviteLink(code))} target="_blank" rel="noopener noreferrer" onClick={() => setOpen(true)}>Share on X</a>
          : canSend && !open && <button type="button" className="btn-ghost" onClick={() => setOpen(true)}>Send a link</button>}
    >
      {canSend && (open || claim.kind === "Share") && (
        <form className="earn-more" onSubmit={onSubmit}>
          <input type="url" required value={url} placeholder={placeholder} aria-label={label} onChange={(e) => setUrl(e.target.value)} />
          <button className="btn-primary" disabled={send.isPending || !url.trim()}>{send.isPending ? "Sending…" : "Send"}</button>
          {send.error && <p role="alert" style={{ flexBasis: "100%", margin: 0, color: "var(--danger)", fontSize: "var(--text-sm)" }}>{(send.error as AppError).message}</p>}
        </form>
      )}
    </Row>
  );
}

function InviteRow({ invite, code }: { invite: NonNullable<Earn["invite"]>; code?: string }) {
  const [copied, setCopied] = useState(false);
  const link = code && inviteLink(code);
  const full = invite.friends >= invite.maximumFriends;

  async function copy() {
    try {
      await navigator.clipboard.writeText(link!);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch { /* clipboard blocked: the link is still on screen */ }
  }

  return (
    <Row
      icon={Friend} title="Invite a friend" credits={invite.credits}
      text={<>
        You both get credits once your friend has connected an account and run a first VM.
        {invite.friends > 0 && ` ${invite.friends} of ${invite.maximumFriends} friends so far.`}
        {full && " Your friends still get theirs."}
      </>}
      action={link && <button type="button" className="btn-ghost" onClick={() => void copy()}>{copied ? "Copied" : "Copy link"}</button>}
    >
      {link && <div className="earn-more mono" style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)", overflowWrap: "anywhere" }}>{link}</div>}
    </Row>
  );
}

export function EarnPage() {
  const { api } = useAuth();
  const { data, error } = useEarn(api);
  const { data: account } = useConnectedAccount(api);
  const offers = !!data && (data.claims.length > 0 || !!data.invite || !!account?.credits);

  return (
    <section style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 860 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline", gap: "var(--space-3)", flexWrap: "wrap" }}>
        <h1 style={{ margin: 0 }}>Earn credits</h1>
        {!!data?.earned && <span style={{ color: "var(--text-secondary)" }}>{amount(data.earned)} earned</span>}
      </div>

      {error && <p role="alert" style={{ color: "var(--danger)" }}>{(error as AppError).message}</p>}
      {data && !offers && <p style={{ color: "var(--text-secondary)" }}>There is nothing to earn at the moment.</p>}
      {offers && (
        <>
          <div className="card">
            {account && (account.provider || account.credits || data.code) && (
              <Row
                icon={account.provider ? <ProviderLogo of={account.provider} /> : <Icon><circle cx="12" cy="8" r="4" /><path d="M4 20c0-3.6 3.6-6 8-6s8 2.4 8 6" /></Icon>}
                title="Connect Google or GitHub" credits={account.credits ?? null} done={!!data.code}
                text={account.provider ? `${providerName(account.provider)} · ${account.email}` : data.code ? "You got these credits." : "We only ask for your e-mail address."}
                action={account.provider && <Link className="btn-ghost" to="/profile">Get credits</Link>}
              >
                {!account.provider && !data.code && <div className="earn-more"><ConnectButtons api={api} providers={account.providers} /></div>}
              </Row>
            )}
            {data.claims.filter((c) => c.kind === "Share").map((c) => <ClaimRow key={c.kind} api={api} claim={c} code={data.code} />)}
            {data.invite && <InviteRow invite={data.invite} code={data.code} />}
            {data.claims.filter((c) => c.kind === "Content").map((c) => <ClaimRow key={c.kind} api={api} claim={c} code={data.code} />)}
          </div>
          {!data.code && <p style={{ margin: 0, color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Connect an account first, then you can do the rest.</p>}
          <p style={{ margin: 0, color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>Earned credits work for VMs on DeCloud's own nodes, with free templates.</p>
        </>
      )}
    </section>
  );
}
