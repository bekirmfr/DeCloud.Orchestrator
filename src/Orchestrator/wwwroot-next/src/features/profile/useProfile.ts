import { useQuery } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import type { SshKeySummary } from "./sshKeys";

// GET /api/user/me → UserProfileResponse. Identity + key counts + VM
// counts. Roles aren't in this response — read those from the auth session.

export interface UserProfile {
  id: string;
  walletAddress: string;
  displayName?: string | null;
  status?: string | number; // UserStatus: Active=0, Suspended=1
  createdAt?: string;
  lastLoginAt?: string;
  sshKeys?: SshKeySummary[];
  totalVms?: number;
  runningVms?: number;
  walletOpensCopies?: boolean; // the owner gave nodes a lock for encrypted copies
}

const STATUS: Record<string, string> = { "0": "Active", "1": "Suspended" };
export function statusLabel(s?: string | number): string {
  if (s == null) return "—";
  if (typeof s === "number") return STATUS[String(s)] ?? String(s);
  return s;
}

/** Suspended by an administrator, or blocked: the server treats both alike. */
export const isSuspended = (p?: UserProfile) => statusLabel(p?.status) === "Suspended";

export function useProfile(api: Api) {
  return useQuery({
    queryKey: ["profile"],
    queryFn: () => api<UserProfile>("/api/user/me"),
  });
}
