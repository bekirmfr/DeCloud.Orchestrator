import { useEffect, useState, type CSSProperties } from "react";
import { useSearchParams } from "react-router-dom";
import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";
import {
  connectResult, providerName, useCollectCredits, useConnect, useConnectedAccount, useDisconnect, type Provider,
} from "./connectedAccount";
import { ProviderLogo } from "./ProviderLogo";

const small: CSSProperties = { color: "var(--text-secondary)", fontSize: "var(--text-sm)", margin: 0 };
const row: CSSProperties = { display: "flex", alignItems: "center", gap: "var(--space-2)", flexWrap: "wrap" };

export function ConnectButtons({ api, providers }: { api: Api; providers: Provider[] }) {
  const connect = useConnect(api);
  return (
    <div style={row}>
      {providers.map((p) => (
        <button key={p} type="button" className="btn-ghost" style={{ gap: "var(--space-2)" }} disabled={connect.isPending} onClick={() => connect.mutate(p)}>
          <ProviderLogo of={p} /> Connect {providerName(p)}
        </button>
      ))}
      {connect.error && <p role="alert" style={{ ...small, color: "var(--danger)" }}>{(connect.error as unknown as AppError).message}</p>}
    </div>
  );
}

/** One line on the overview, until an account is connected. */
export function ConnectOffer({ api }: { api: Api }) {
  const { data } = useConnectedAccount(api);
  if (!data?.credits || data.provider) return null;
  return (
    <section className="card" style={{ ...row, justifyContent: "space-between", gap: "var(--space-3)", padding: "14px 18px" }}>
      <div>
        <div style={{ fontWeight: "var(--fw-semibold)" as CSSProperties["fontWeight"] }}>Get {data.credits} credits to try DeCloud</div>
        <p style={small}>Connect one of your accounts. We only ask for your e-mail address.</p>
      </div>
      <ConnectButtons api={api} providers={data.providers} />
    </section>
  );
}

/** On the profile page, where the provider also sends people back to. */
export function ConnectedAccountCard({ api, style }: { api: Api; style: CSSProperties }) {
  const { data } = useConnectedAccount(api);
  const disconnect = useDisconnect(api);
  const collect = useCollectCredits(api);
  const [params, setParams] = useSearchParams();
  const [result, setResult] = useState(() => connectResult(params.get("connect")));
  // Said once: a reload or a bookmark must not say it again.
  useEffect(() => { if (params.has("connect")) setParams({}, { replace: true }); }, [params, setParams]);

  if (!data || (!data.providers.length && !data.provider)) return null;
  const error = ((disconnect.error ?? collect.error) as AppError | null)?.message;

  function onDisconnect() {
    if (!window.confirm("Disconnect this account? We delete its e-mail address. Your credits stay.")) return;
    setResult(null);
    disconnect.mutate();
  }

  return (
    <section style={{ ...style, gap: "var(--space-3)" }}>
      <h2 style={{ margin: 0, fontFamily: "var(--font-display)", fontSize: "var(--text-md)", fontWeight: 600 }}>Connected account</h2>
      {data.provider ? (
        <div style={{ ...row, justifyContent: "space-between" }}>
          <span style={{ ...row, flexWrap: "nowrap", minWidth: 0 }}>
            <ProviderLogo of={data.provider} />
            <span style={{ overflowWrap: "anywhere" }}>{providerName(data.provider)} · {data.email}</span>
          </span>
          <span style={row}>
            {data.credits && (
              <button type="button" className="btn-primary" disabled={collect.isPending} onClick={() => { setResult(null); collect.mutate(); }}>
                Get {data.credits} credits
              </button>
            )}
            <button type="button" className="btn-ghost" disabled={disconnect.isPending} onClick={onDisconnect}>Disconnect</button>
          </span>
        </div>
      ) : (
        <>
          <p style={small}>
            {data.credits ? `Connect a Google or GitHub account and get ${data.credits} credits. ` : "Connect a Google or GitHub account. "}
            We only ask for your e-mail address. You still sign in with your wallet.
          </p>
          <ConnectButtons api={api} providers={data.providers} />
        </>
      )}
      {result && <p role="status" style={{ ...small, color: result.ok ? "var(--success)" : "var(--danger)" }}>{result.text}</p>}
      {error && <p role="alert" style={{ ...small, color: "var(--danger)" }}>{error}</p>}
    </section>
  );
}
