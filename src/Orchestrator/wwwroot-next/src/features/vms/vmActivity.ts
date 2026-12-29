import { useQuery } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// The log the server keeps for each VM (VirtualMachine.Messages, the newest 100).

export interface VmLogEntry {
  timestamp: string;
  level: string | number; // VmMessageLevel: Info, Warning, Error; may arrive as its number
  source: string;
  text: string;
}

export interface VmActivity extends VmLogEntry {
  vmId: string;
  vmName: string;
}

export type ActivityTone = "info" | "warning" | "error";

export function activityTone(level: string | number): ActivityTone {
  if (level === 1 || level === "Warning") return "warning";
  if (level === 2 || level === "Error") return "error";
  return "info";
}

/** Who did it, as the person looking at it would say it. */
export function activityBy(source: string, isOwner: boolean): string {
  if (source === "user") return isOwner ? "You" : "Owner";
  if (source === "admin" || source === "compliance") return "Administrator";
  return "System";
}

/** The time for something of today, with the day for anything older. */
export function shortTime(timestamp: string, now = new Date()): string {
  const at = new Date(timestamp);
  return at.toDateString() === now.toDateString()
    ? at.toLocaleTimeString(undefined, { timeStyle: "short" })
    : at.toLocaleString(undefined, { day: "numeric", month: "short", hour: "numeric", minute: "2-digit" });
}

/** The server writes deadlines in UTC ("30 Dec 2026 14:58 UTC"), because the same text can go out by email. Here they are in local time. */
export const inLocalTime = (text: string) =>
  text.replace(/\b\d{1,2} [A-Z][a-z]{2} \d{4} \d{2}:\d{2} UTC\b/g, (utc) => {
    const at = new Date(utc);
    return Number.isNaN(at.getTime()) ? utc : at.toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
  });

/** The newest lines over all of the user's VMs. A status change reloads them (useUserRealtime). */
export function useRecentActivity(api: Api) {
  return useQuery({
    queryKey: ["vm-activity"],
    queryFn: () => api<VmActivity[]>("/api/vms/activity?limit=100"),
  });
}
