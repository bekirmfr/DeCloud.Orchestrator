// A refresh token works only ONCE: the server replaces it on every use and refuses the
// old one with 401, which this app reads as "signed out". So two refreshes must never
// overlap: not from two requests on a page, nor from two tabs (they share the cookie).

/** Callers that arrive while a refresh is running get that refresh's result. Tabs take turns. */
export function refreshOnce<T>(run: () => Promise<T>): () => Promise<T> {
  let running: Promise<T> | null = null;
  return () => {
    running ??= inTurn(run).finally(() => { running = null; });
    return running;
  };
}

async function inTurn<T>(run: () => Promise<T>): Promise<T> {
  // Browsers offer locks only on https and localhost. Elsewhere tabs can still overlap.
  if (!globalThis.navigator?.locks) return run();
  return await navigator.locks.request("dc-refresh", run);
}
