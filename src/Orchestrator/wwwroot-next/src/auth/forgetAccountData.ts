import type { QueryClient } from "@tanstack/react-query";

/**
 * Drop what was loaded for the wallet that leaves, so the next one never sees it. The
 * cache keys don't name the wallet. Everything goes, so that a new kind of data is
 * covered without a list to keep. One exception: deposit-info is public, and NetworkGate
 * needs it to keep the app on screen.
 */
export function forgetAccountData(queryClient: QueryClient) {
  queryClient.removeQueries({ predicate: (q) => q.queryKey[0] !== "deposit-info" });
}
