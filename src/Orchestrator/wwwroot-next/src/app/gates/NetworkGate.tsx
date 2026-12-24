import type { ReactNode } from "react";
import type { AppKitNetwork } from "@reown/appkit/networks";
import { createApi } from "../../api/client";
import { networkForChain } from "../../auth/network";
import { useDepositInfo } from "../../features/billing/useBalance";
import { GateScreen } from "./GateScreen";

// deposit-info is public, and nobody is signed in yet when this asks for it.
const publicApi = createApi({ getToken: () => null, refresh: async () => false });

// Outermost gate: the wallet and the sign-in message are tied to the network the
// server runs on, so nothing starts before the server has named it.
export function NetworkGate({ children }: { children: (network: AppKitNetwork) => ReactNode }) {
  const { data, isPending, isFetching, refetch } = useDepositInfo(publicApi);
  const network = networkForChain(data?.chainId);

  if (network) return <>{children(network)}</>;

  if (isPending && isFetching) {
    return (
      <GateScreen title="Opening DeCloud">
        <p role="status">Contacting the server…</p>
      </GateScreen>
    );
  }

  return (
    <GateScreen title={data ? "Unknown network" : "Can't reach DeCloud"}>
      <p role="alert">
        {data
          ? `The server runs on a network this app does not know${data.chainId ? ` (chain ${data.chainId})` : ""}. Reload the page; if this stays, the app needs an update.`
          : "The server did not answer. Check your connection and try again."}
      </p>
      <button className="btn-primary" disabled={isFetching} onClick={() => void refetch()}>
        {isFetching ? "Trying…" : "Try again"}
      </button>
    </GateScreen>
  );
}
