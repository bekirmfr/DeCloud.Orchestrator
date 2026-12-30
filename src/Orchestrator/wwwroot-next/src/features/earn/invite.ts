import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";

// A friend's link (/i/<code>) leads to /app/?invite=<code>. The code is kept until this visitor
// has signed in, and then told to the server once.

const STORED = "decloud:invite";
const CODE = /^[a-z0-9]{10}$/;

export const inviteLink = (code: string) => `${window.location.origin}/i/${code}`;

/** Before the app starts: keeps the code and takes it out of the address. */
export function rememberInvite(): void {
  const url = new URL(window.location.href);
  const code = url.searchParams.get("invite");
  if (code === null) return;
  url.searchParams.delete("invite");
  window.history.replaceState(null, "", url);
  if (!CODE.test(code)) return;
  try {
    localStorage.setItem(STORED, code);
  } catch { /* no storage: the visitor can still sign in, only the friend gets nothing */ }
}

export async function tellInvite(api: Api): Promise<boolean> {
  const code = localStorage.getItem(STORED);
  if (!code) return false;
  try {
    const counts = await api<boolean>("/api/earn/invited", { method: "POST", body: JSON.stringify({ code }) });
    localStorage.removeItem(STORED);
    return counts;
  } catch (e) {
    // Tried again with the next visit, unless the server doesn't want it at all.
    const status = (e as AppError).status;
    if (status !== undefined && status >= 400 && status < 500 && status !== 401 && status !== 429) localStorage.removeItem(STORED);
    return false;
  }
}

/** For the signed-in part of the app. */
export function useTellInvite(api: Api): void {
  const qc = useQueryClient();
  useEffect(() => {
    void tellInvite(api).then((counts) => { if (counts) void qc.invalidateQueries({ queryKey: ["earn"] }); }).catch(() => {});
  }, [api, qc]);
}
