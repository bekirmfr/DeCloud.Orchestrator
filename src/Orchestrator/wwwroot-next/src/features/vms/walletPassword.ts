import type { Api } from "../../api/client";
import { AppError } from "../../api/errors";
import { createWalletCrypto } from "../../auth/walletCrypto";
import { giveLock } from "./copyLocks";

// VM root password, wallet-secured. The password is shown once at deploy; the
// user signs to store it encrypted (POST secure-password) and can later reveal
// it by signing again (GET encrypted-password → decrypt). Uses the existing
// walletCrypto, whose envelope is byte-compatible with the legacy app, so
// passwords saved by either UI decrypt in both.

interface EncryptedPasswordResponse {
  encryptedPassword: string | null;
  isSecured: boolean;
}

/** Encrypt the plaintext with a wallet-derived key and store the envelope, in place of
 *  an earlier one: from the deploy password reveal, and when the password is changed. */
export async function saveEncryptedPassword(
  api: Api,
  vmId: string,
  plaintext: string,
  signMessage: (message: string) => Promise<string>,
): Promise<void> {
  const wc = createWalletCrypto();
  let signature = "";
  await wc.init(async (message) => (signature = await signMessage(message)));
  const envelope = await wc.encrypt(plaintext);
  await api(`/api/vms/${vmId}/secure-password`, {
    method: "POST",
    body: JSON.stringify({ encryptedPassword: envelope }),
  });
  // The same signature also makes the lock for the copies of the owner's VMs, so the wallet isn't
  // asked twice. The password is saved either way, and the VM's page offers it again.
  await giveLock(api, signature).catch(() => {});
}

export const NOT_SAVED = "No saved password for this VM — it was only shown once, at deploy time.";

/** Fetch the stored envelope and decrypt it with the wallet. Throws a friendly
 *  message if the VM has no saved password (it was only shown at deploy time). */
export async function revealPassword(
  api: Api,
  vmId: string,
  signMessage: (message: string) => Promise<string>,
): Promise<string> {
  let res: EncryptedPasswordResponse;
  try {
    res = await api<EncryptedPasswordResponse>(`/api/vms/${vmId}/encrypted-password`);
  } catch (e) {
    // The endpoint answers 400 only when nothing is stored.
    if (e instanceof AppError && e.status === 400) throw new Error(NOT_SAVED);
    throw new Error("Couldn't get the saved password from the server. Try again in a moment.");
  }
  if (!res.isSecured || !res.encryptedPassword) {
    throw new Error(NOT_SAVED);
  }
  const wc = createWalletCrypto();
  await wc.init(signMessage);
  return wc.decrypt(res.encryptedPassword);
}
