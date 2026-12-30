import { createContext, useCallback, useContext, useEffect, useMemo, useReducer, useRef, useState, type ReactNode } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { AppKitNetwork } from "@reown/appkit/networks";
import type { AuthUser, DerivedStatus, SessionState, WalletState } from "./types";
import { deriveStatus } from "./deriveStatus";
import { sessionReducer, performRefresh } from "./sessionMachine";
import { tokenStore } from "./tokenStore";
import { refreshOnce } from "./refreshOnce";
import { forgetAccountData } from "./forgetAccountData";
import { createApi, type Api } from "../api/client";
import { createWalletAdapter, type SocialAccount, type WalletAdapter } from "./walletState";
import { createDecloudSiweConfig } from "./siwe";

// Same-origin deployment (served at /app by ASP.NET), so requests are relative.
const ORCHESTRATOR_URL = "";

export interface AuthContextValue {
    wallet: WalletState;
    session: SessionState;
    status: DerivedStatus;
    api: Api;
    /** The access token, renewed first if it has run out. For connections that `api` can't make. */
    getFreshToken(): Promise<string | null>;
    connect(): Promise<void>;
    /** What people without a wallet can sign in with. Empty until Reown has answered. */
    socialAccounts: SocialAccount[];
    connectSocialAccount(account: SocialAccount): Promise<void>;
    disconnect(): Promise<void>;
    signIn(): Promise<void>;
    signOut(): Promise<void>;
    switchToExpectedChain(): Promise<void>;
    /** Sign an arbitrary message with the connected wallet (for client-side
     *  encryption like the VM-password reveal). Delegates to the wallet adapter. */
    signMessage(message: string): Promise<string>;
    /** Ethers signer for on-chain writes (buying credits, withdrawing earnings). Delegates to the wallet adapter. */
    getSigner(): Promise<import("ethers").Signer>;
}

const AuthContext = createContext<AuthContextValue | null>(null);

export function useAuth(): AuthContextValue {
    const ctx = useContext(AuthContext);
    if (!ctx) throw new Error("useAuth must be used within <AuthProvider>");
    return ctx;
}

/** Map the raw server `User` JSON to our AuthUser (roles, not isAdmin). */
function mapUser(raw: any): AuthUser {
    return {
        id: raw.id,
        walletAddress: raw.walletAddress ?? raw.id,
        roles: Array.isArray(raw.roles) ? raw.roles : ["User"],
        username: raw.username ?? null,
        displayName: raw.displayName ?? null,
    };
}

// Hits the refresh endpoint (httpOnly `dc_rt` cookie rides via credentials).
// Returns full session material on success (restore needs the user), false when
// definitively expired (401), null when unverifiable (transport/5xx).
// One for the whole page: restore, api and hub must share it (see refreshOnce).
const callRefresh = refreshOnce(async (): Promise<{ token: string; user: AuthUser } | false | null> => {
    try {
        const res = await fetch(`${ORCHESTRATOR_URL}/api/auth/refresh`, {
            method: "POST",
            credentials: "include",
        });
        if (res.status === 401) return false; // definitively expired
        if (!res.ok) return null; // transient → uncertain
        const body = await res.json();
        const token = body?.data?.accessToken;
        const user = body?.data?.user;
        if (!token || !user) return null;
        return { token, user: mapUser(user) };
    } catch {
        return null; // transport failure → uncertain, never "expired"
    }
});

/** `network` is the one the server runs on (NetworkGate). It is fixed for the life of the page. */
export function AuthProvider({ network, children }: { network: AppKitNetwork; children: ReactNode }) {
    const expectedChainId = Number(network.id);
    const [session, dispatch] = useReducer(sessionReducer, { kind: "anonymous" } as SessionState);
    const queryClient = useQueryClient();
    // Whose data the query cache holds. Outlives an expired session: the next sign-in may be another wallet.
    const cachedForRef = useRef<string | null>(null);
    const [wallet, setWallet] = useState<WalletState>({ kind: "disconnected" });
    const [socialAccounts, setSocialAccounts] = useState<SocialAccount[]>([]);
    const adapterRef = useRef<WalletAdapter | null>(null);
    // Resolves WITH the restored address, not just void: dispatch schedules a
    // render, so sessionRef is still "anonymous" when this promise settles.
    const restoreRef = useRef<Promise<{ address: string } | null> | null>(null);
    // Mirror of `session` for callbacks built once and never rebuilt — the SIWE
    // config closes over its first render's values, so reading `session` directly
    // there would pin it to "anonymous" forever.
    const sessionRef = useRef<SessionState>(session);
    sessionRef.current = session;

    // performRefresh (api 401 path) only needs the token to re-arm; adapt the shape.
    const refreshDeps = useMemo(
        () => ({
            callRefresh: async () => {
                const r = await callRefresh();
                return r ? { token: r.token } : r; // {token} | false | null
            },
        }),
        []
    );

    // Tri-state refresh: dispatches REFRESH_OK/EXPIRED/UNVERIFIABLE and updates the store.
    const refresh = useCallback(() => performRefresh(refreshDeps, dispatch, tokenStore.set), [refreshDeps]);

    // The single API boundary every feature uses. On 401 it refreshes and retries once.
    const api = useMemo(
        () =>
            createApi({
                getToken: () => tokenStore.get(),
                refresh,
            }),
        [refresh]
    );

    const getFreshToken = useCallback(async () => {
        if (tokenStore.isExpired()) await refresh();
        return tokenStore.get();
    }, [refresh]);

    // Create the AppKit adapter ONCE (createAppKit is a singleton), but (re)subscribe
    // on EVERY effect run so React StrictMode's mount→unmount→remount re-establishes
    // the wallet subscription instead of tearing it down for good. `dispatch` is
    // stable, so building the config once is safe.
    useEffect(() => {
        if (!adapterRef.current) {
            const siweConfig = createDecloudSiweConfig({
                orchestratorUrl: ORCHESTRATOR_URL,
                chainId: expectedChainId,
                // Fresh sign-in completion (AppKit SIWE verifyMessage → here).
                onAuthenticated: (accessToken: string, user: any) => {
                    const u = mapUser(user);
                    if (cachedForRef.current !== u.walletAddress) forgetAccountData(queryClient);
                    cachedForRef.current = u.walletAddress;
                    tokenStore.set(accessToken);
                    dispatch({ type: "AUTH_SUCCESS", token: accessToken, address: u.walletAddress, user: u });
                },
                // AppKit asks whether a session exists; answer from ours rather than
                // letting it query the server independently and race the restore.
                getCurrentSession: async () => {
                    // Prefer whatever the restore resolved with; fall back to the ref
                    // for later calls, once a render has landed.
                    const restored = await restoreRef.current;
                    const s = sessionRef.current;
                    const address =
                        s.kind === "authenticated" || s.kind === "uncertain"
                            ? s.address
                            : restored?.address;
                    if (!address) return null;
                    const w = adapterRef.current?.getState();
                    return {
                        address,
                        chainId: w && w.kind === "connected" ? w.chainId : expectedChainId,
                    };
                },
                onSignOut: () => {
                    tokenStore.clear();
                    dispatch({ type: "SIGN_OUT" });
                    forgetAccountData(queryClient);
                },
            });

            // Restore-on-mount, ONCE: getSession restores the ADDRESS but never fires
            // onAuthenticated and returns no token. If a mirrored-token hint says this
            // user was signed in, ESTABLISH the session from the refresh cookie
            // (AUTH_SUCCESS with the user) — NOT performRefresh, which no-ops from `anonymous`.
            if (tokenStore.get()) {
                restoreRef.current = callRefresh().then((r) => {
                    if (!r) {
                        tokenStore.clear(); // stale hint; stay anonymous
                        return null;
                    }
                    cachedForRef.current = r.user.walletAddress;
                    tokenStore.set(r.token);
                    dispatch({ type: "AUTH_SUCCESS", token: r.token, address: r.user.walletAddress, user: r.user });
                    // Resolve WITH the address. dispatch only SCHEDULES a render, so
                    // sessionRef is still "anonymous" when this promise settles —
                    // awaiting it was not enough on its own.
                    return { address: r.user.walletAddress };
                });
            }

            adapterRef.current = createWalletAdapter(siweConfig, network);
        }

        // (Re)subscribe every run — StrictMode-safe.
        setWallet(adapterRef.current.getState());
        const unsub = adapterRef.current.subscribe(setWallet);
        const unsubSocial = adapterRef.current.subscribeSocialAccounts(setSocialAccounts);
        return () => { unsub(); unsubSocial(); };
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, []);

    const status = useMemo(() => deriveStatus(wallet, session, expectedChainId), [wallet, session, expectedChainId]);

    const value: AuthContextValue = {
        wallet,
        session,
        status,
        api,
        getFreshToken,
        connect: () => adapterRef.current!.connect(),
        socialAccounts,
        connectSocialAccount: (account) => adapterRef.current!.connectSocialAccount(account),
        disconnect: () => adapterRef.current!.disconnect(),
        // Opening the AppKit modal drives the SIWE flow (connect → sign → onAuthenticated).
        // For the NEEDS_AUTH / ADDRESS_MISMATCH case (already connected, not signed in),
        // AppKit prompts the signature. CONFIRM this is the right trigger vs a dedicated API.
        signIn: () => adapterRef.current!.connect(),
        signOut: async () => {
            await adapterRef.current!.disconnect();
            tokenStore.clear();
            dispatch({ type: "SIGN_OUT" });
            forgetAccountData(queryClient);
        },
        switchToExpectedChain: () => adapterRef.current!.switchChain(expectedChainId),
        signMessage: (message: string) => adapterRef.current!.signMessage(message),
        getSigner: () => adapterRef.current!.getSigner(),
    };

    return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}