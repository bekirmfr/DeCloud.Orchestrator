import { polygon, polygonAmoy, type AppKitNetwork } from "@reown/appkit/networks";

/** The networks DeCloud can run on. The server says which one it is. */
const NETWORKS: AppKitNetwork[] = [polygonAmoy, polygon];

/** The wallet library's entry for the chain id the server reports, or null when the
 *  app does not know that chain. Never a default: a guess here once pointed every
 *  server build at mainnet (docs/FRONTEND_REMAKE_IMPLEMENTATION.md §6.11). */
export function networkForChain(chainId: string | number | null | undefined): AppKitNetwork | null {
    return NETWORKS.find((n) => String(n.id) === String(chainId)) ?? null;
}
