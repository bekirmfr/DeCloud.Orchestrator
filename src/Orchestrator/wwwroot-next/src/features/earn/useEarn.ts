import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// GET /api/earn: what a customer can do for credits, and what they already got.

export type ClaimKind = "Share" | "Content";

export interface Claim {
  kind: ClaimKind;
  credits: number;
  url?: string;
  status?: "Waiting" | "Approved" | "Refused";
  reason?: string;
}

export interface Earn {
  earned: number;
  code?: string; // for the customer's own link; only once they got the credits for connecting an account
  claims: Claim[]; // only what gives credits on this server
  invite?: { credits: number; friends: number; maximumFriends: number };
}

export interface ClaimToReview {
  id: string;
  wallet: string;
  kind: ClaimKind;
  url: string;
  sentAt: string;
  credits: number;
  code: string;
}

const KEY = ["earn"];
const REVIEW_KEY = ["admin", "rewards"];

export const useEarn = (api: Api) => useQuery({ queryKey: KEY, queryFn: () => api<Earn>("/api/earn") });

export function useSendClaim(api: Api, kind: ClaimKind) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (url: string) => api<boolean>(`/api/earn/claims/${kind}`, { method: "POST", body: JSON.stringify({ url }) }),
    onSuccess: () => qc.invalidateQueries({ queryKey: KEY }),
  });
}

export const useClaimsToReview = (api: Api) =>
  useQuery({ queryKey: REVIEW_KEY, queryFn: () => api<ClaimToReview[]>("/api/admin/rewards") });

/** Approves without a reason, refuses with one. */
export function useDecide(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, reason }: { id: string; reason?: string }) =>
      api<boolean>(`/api/admin/rewards/${encodeURIComponent(id)}/${reason ? "refuse" : "approve"}`,
        { method: "POST", ...(reason && { body: JSON.stringify({ reason }) }) }),
    onSettled: () => qc.invalidateQueries({ queryKey: REVIEW_KEY }),
  });
}

/** X's own page for writing a post. "#ad", because X wants posts marked that somebody gets something for. */
export const postUrl = (link: string) =>
  `https://x.com/intent/tweet?${new URLSearchParams({ text: `I'm trying DeCloud, a cloud that runs on independent computers. #ad\n${link}` })}`;
