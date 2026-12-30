import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// The Google or GitHub account connected to this wallet, and the credits for connecting one.

export type Provider = "google" | "github";

export interface ConnectedAccount {
  providers: Provider[]; // what this server can connect
  provider?: Provider;
  email?: string;
  connectedAt?: string;
  credits?: number; // what connecting gives, or still gives
}

const PATH = "/api/user/me/connected-account";
const KEY = ["connected-account"];

export const providerName = (p: Provider) => (p === "google" ? "Google" : "GitHub");

export function useConnectedAccount(api: Api) {
  return useQuery({ queryKey: KEY, queryFn: () => api<ConnectedAccount>(PATH) });
}

/** Leaves this page for the provider's. It leads back to the profile page (connectResult). */
export function useConnect(api: Api) {
  return useMutation({
    mutationFn: async (provider: Provider) => {
      const { url } = await api<{ url: string }>(`${PATH}/${provider}`, { method: "POST" });
      window.location.assign(url);
      return new Promise<never>(() => {}); // stays pending until the browser is gone
    },
  });
}

function useChange(api: Api, path: string, method: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: () => api(path, { method }),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: KEY });
      void qc.invalidateQueries({ queryKey: ["balance"] });
    },
  });
}

export const useDisconnect = (api: Api) => useChange(api, PATH, "DELETE");
export const useCollectCredits = (api: Api) => useChange(api, `${PATH}/credits`, "POST");

/** What to say after coming back from the provider, by the word in the address. */
export function connectResult(word: string | null): { ok: boolean; text: string } | null {
  switch (word) {
    case "connectedwithcredits": return { ok: true, text: "Connected. Your credits were added." };
    case "connected": return { ok: true, text: "Connected." };
    case "inuse": return { ok: false, text: "This account is already connected to another DeCloud account. Disconnect it there first." };
    case "unconfirmed": return { ok: false, text: "The e-mail address of this account isn't confirmed yet. Confirm it there, then try again." };
    case "failed": return { ok: false, text: "The account was not connected. Please try again." };
    default: return null;
  }
}
