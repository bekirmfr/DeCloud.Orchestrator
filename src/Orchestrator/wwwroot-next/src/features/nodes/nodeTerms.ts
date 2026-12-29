// Extra terms that a node's owner sets, and what a customer accepted (NodeTerms.cs).
// A VM only goes to nodes whose terms its owner has accepted; the server checks it.

export const NODE_USES = [
  { use: "CryptoMining", name: "Mining cryptocurrency", promise: "I won’t mine cryptocurrency" },
  { use: "BulkEmail", name: "Sending bulk email", promise: "I won’t send bulk email" },
  { use: "AdultContent", name: "Adult content", promise: "I won’t host adult content" },
  { use: "Gambling", name: "Gambling", promise: "I won’t run gambling" },
  { use: "PublicProxy", name: "Public VPN, proxy or Tor", promise: "I won’t run a public VPN, proxy or Tor" },
  { use: "NetworkScanning", name: "Network scanning and security testing", promise: "I won’t scan networks or test their security" },
  { use: "Torrents", name: "Torrents and file sharing", promise: "I won’t run torrents or file sharing" },
  { use: "AutomatedTraffic", name: "Bots, heavy scraping and traffic exchange", promise: "I won’t run bots, heavy scraping or traffic exchange" },
] as const;

export type NodeUse = (typeof NODE_USES)[number]["use"];

export interface NodeTerms {
  forbidden: NodeUse[];
  conditionsUrl?: string | null;
}

export interface AcceptedTerms {
  forbidden: NodeUse[];
  conditionsUrls: string[];
}

export const NOTHING_ACCEPTED: AcceptedTerms = { forbidden: [], conditionsUrls: [] };

export const isAccepted = (terms: NodeTerms | null | undefined, accepted?: AcceptedTerms | null): boolean =>
  !terms || (terms.forbidden.every((use) => accepted?.forbidden.includes(use)) &&
    (!terms.conditionsUrl || !!accepted?.conditionsUrls.includes(terms.conditionsUrl)));

/** Accepting everything that one node asks. */
export const acceptAll = (terms: NodeTerms): AcceptedTerms =>
  ({ forbidden: terms.forbidden, conditionsUrls: terms.conditionsUrl ? [terms.conditionsUrl] : [] });

/** What there is to accept on these nodes, each with the number of nodes that ask for it. */
export function termsToAccept(nodes: NodeTerms[]) {
  const links = [...new Set(nodes.flatMap((n) => n.conditionsUrl ?? []))];
  return {
    uses: NODE_USES
      .map((u) => ({ ...u, count: nodes.filter((n) => n.forbidden.includes(u.use)).length }))
      .filter((u) => u.count > 0),
    links: links.map((url) => ({ url, count: nodes.filter((n) => n.conditionsUrl === url).length })),
  };
}

export const toggle = <T,>(list: T[], item: T): T[] =>
  list.includes(item) ? list.filter((x) => x !== item) : [...list, item];

export const nodeCount = (n: number) => `${n} ${n === 1 ? "node" : "nodes"}`;
