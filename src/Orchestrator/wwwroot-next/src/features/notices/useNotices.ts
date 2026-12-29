import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";

// GET /api/user/me/notices: what the owner of this wallet should know, newest first.
// The hub says when there is a new one (useUserRealtime).

export interface Notice {
  id: string;
  level: string | number; // VmMessageLevel, see activityTone
  text: string;
  link: string; // a page of this app
  createdAt: string;
}

export interface Notices {
  items: Notice[];
  unread: number;
}

const KEY = ["notices"];

export function useNotices(api: Api) {
  return useQuery({ queryKey: KEY, queryFn: () => api<Notices>("/api/user/me/notices") });
}

/** Marks everything up to the newest notice on the screen as read, not one that arrived since. */
export function useReadNotices(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (upTo: string) =>
      api<boolean>("/api/user/me/notices/read", { method: "PUT", body: JSON.stringify({ upTo }) }),
    onSettled: () => qc.invalidateQueries({ queryKey: KEY }),
  });
}

/** What the number on the bell says. The server counts no further than the 50 it sends. */
export const unreadLabel = (unread: number) => (unread > 9 ? "9+" : String(unread));
