import { useMutation, useQueryClient } from "@tanstack/react-query";
import type { Api } from "../../api/client";

export interface SshKeySummary {
  id: string;
  name: string;
  fingerprint: string;
  createdAt: string;
}

/** Why a pasted text can't be a public key, null if it looks like one. The server checks its content. */
export function keyProblem(text: string): string | null {
  const key = text.trim();
  if (/PRIVATE KEY/.test(key)) return "This is a private key. Never give it to anybody. Paste the file that ends with .pub.";
  if (/[\r\n]/.test(key)) return "Paste one key, on one line.";
  if (!/^(ssh-|ecdsa-|sk-)\S+ \S+/.test(key)) return "This is not a public SSH key. It starts with ssh-ed25519 or ssh-rsa, for example.";
  return null;
}

/** The comment at the end of a public key, such as anna@laptop. */
export const keyComment = (text: string) => text.trim().split(/\s+/).slice(2).join(" ");

export function useAddSshKey(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (key: { name: string; publicKey: string }) =>
      api("/api/user/me/ssh-keys", { method: "POST", body: JSON.stringify(key) }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["profile"] }),
  });
}

export function useRemoveSshKey(api: Api) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => api(`/api/user/me/ssh-keys/${id}`, { method: "DELETE" }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["profile"] }),
  });
}
