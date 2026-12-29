import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from "@microsoft/signalr";
import { useAuth } from "../auth/AuthProvider";

// ONE hub connection for the whole app (DESIGN §6.9). Owned here, started when the
// session is authenticated, torn down on sign-out. Components don't build their own
// connections — they consume this one and (un)subscribe to per-VM groups.
//
// Auth: the hub reads the JWT from the `access_token` QUERY param (browsers can't
// set Authorization headers on WebSockets — confirmed in Program.cs OnMessageReceived).
// The signalr client appends it automatically when given an accessTokenFactory.
//
// Reconnects: SignalR does NOT replay events missed while disconnected, and every
// broadcast in this system is change-gated — the server only sends when something
// actually differs. So a status, services or access-info transition that happens
// during a gap is gone for good, not delayed. On reconnect we therefore re-sync
// from REST rather than assume nothing moved.

// The library gives up after four tries (42 seconds) and never retries a failed
// first start. An update of the server can take longer, so this keeps trying.
const RETRY_DELAYS = [0, 2_000, 10_000];
export const retryDelay = (tries: number) => RETRY_DELAYS[tries] ?? 30_000;

interface HubContextValue {
    connection: HubConnection | null;
    ready: boolean;
}

const HubContext = createContext<HubContextValue>({ connection: null, ready: false });

export function useHub(): HubContextValue {
    return useContext(HubContext);
}

export function HubProvider({ children }: { children: ReactNode }) {
    const { session, getFreshToken } = useAuth();
    const authed = session.kind === "authenticated" || session.kind === "uncertain";
    const connRef = useRef<HubConnection | null>(null);
    const [ready, setReady] = useState(false);
    const qc = useQueryClient();

    useEffect(() => {
        if (!authed) return;

        const connection = new HubConnectionBuilder()
            .withUrl("/hub/orchestrator", {
                // Asked at each (re)connect. The hub refuses a token that has run out, and
                // it often has by then: a laptop that slept reconnects before any request.
                accessTokenFactory: async () => (await getFreshToken()) ?? "",
            })
            .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (c) => retryDelay(c.previousRetryCount) })
            .configureLogging(LogLevel.Warning)
            .build();

        connRef.current = connection;
        let cancelled = false;
        let timer: ReturnType<typeof setTimeout> | undefined;

        const start = (tries: number) => {
            connection.start().then(
                () => { if (!cancelled) { if (tries > 0) resync(); setReady(true); } },
                (e) => {
                    if (cancelled) return;
                    console.warn("[hub] start failed:", e);
                    timer = setTimeout(() => start(tries + 1), retryDelay(tries + 1));
                });
        };

        const resync = () => {
            // Re-sync everything the hub feeds. Cheap (a handful of cached queries)
            // against the alternative: a cockpit silently stuck on a status the VM
            // left while the socket was down.
            qc.invalidateQueries({ queryKey: ["vm"] });
            qc.invalidateQueries({ queryKey: ["vms"] });
            qc.invalidateQueries({ queryKey: ["vm-metrics"] });
            qc.invalidateQueries({ queryKey: ["balance"] });
            qc.invalidateQueries({ queryKey: ["notices"] });
        };

        connection.onreconnected(() => { setReady(true); resync(); });
        connection.onreconnecting(() => setReady(false));
        // The server ended it for good, or this effect did (then `cancelled` is set).
        connection.onclose(() => {
            if (cancelled) return;
            setReady(false);
            timer = setTimeout(() => start(1), retryDelay(1));
        });
        start(0);

        return () => {
            cancelled = true;
            clearTimeout(timer);
            setReady(false);
            connRef.current = null;
            // stop() is fire-and-forget on unmount; guard state to avoid double-stop.
            if (connection.state !== HubConnectionState.Disconnected) {
                connection.stop().catch(() => { /* already tearing down */ });
            }
        };
    }, [authed, qc, getFreshToken]);

    return (
        <HubContext.Provider value={{ connection: connRef.current, ready }}>
            {children}
        </HubContext.Provider>
    );
}