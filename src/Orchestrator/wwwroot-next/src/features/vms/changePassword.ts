import type { Api } from "../../api/client";
import { ENCRYPTION_MESSAGE } from "../../auth/walletCrypto";
import { WRONG_LOGIN } from "./fileConnection";
import { hiddenTerminal, TerminalOutput } from "./hiddenTerminal";
import { NOT_SAVED, revealPassword, saveEncryptedPassword } from "./walletPassword";

// Changes the root password inside a running VM and saves it for the owner's wallet. The saved
// one is replaced only after a login with the new one worked, so that it never shows a password
// that doesn't open the VM.

/** Letters that look alike are left out, as in the server's first password (VmService.GeneratePassword). */
const ALPHABET = "abcdefghjkmnpqrstuvwxyz23456789";

/** Four groups of five, about 99 bits. */
export function suggestPassword(): string {
  const fair = 256 - (256 % ALPHABET.length); // beyond it, the first letters would come up more often
  let letters = "";
  while (letters.length < 20) {
    for (const byte of crypto.getRandomValues(new Uint8Array(32))) {
      if (byte < fair && letters.length < 20) letters += ALPHABET[byte % ALPHABET.length];
    }
  }
  return letters.match(/.{5}/g)!.join("-");
}

/** Why it can't be used, or null. One that is set already may be short: it is only saved. */
export function passwordProblem(password: string, setAlready: boolean): string | null {
  if (!password) return "Enter a password.";
  if (!/^[\x20-\x7e]*$/.test(password) || password.trim() !== password)
    return "Use only letters, digits and signs of an English keyboard, without a space at the start or end.";
  if (setAlready) return null;
  return password.length < 12 ? "Use at least 12 characters." : password.length > 128 ? "Use at most 128 characters." : null;
}

// The password is typed only once the VM no longer echoes, and chpasswd reads it from a pipe. So it
// is in no history, no list of processes and no output. Works in bash and in Alpine's ash.
export const SET_LINE = "stty -echo; echo \"vm-password-wanted:$?\"; IFS= read -r p; stty echo; " +
  "printf 'root:%s\\n' \"$p\" | chpasswd; echo \"vm-password-ended:$?\"; unset p\n";

export class PasswordOutput extends TerminalOutput {
  constructor() { super("vm-password-ended"); }
  get wanted() { return /vm-password-wanted:\d/.test(this.text); }
}

const LIMITS = { patience: 45_000, tooLong: "The VM took too long to answer. Try again.", stopped: "Stopped." };

/** `onSent` is called when the VM may have the new password from now on, also if the connection is lost then. */
function setPassword(api: Api, vmId: string, old: string, password: string, onSent: () => void, signal: AbortSignal) {
  let typed = 0;
  return hiddenTerminal(api, vmId, { username: "root", password: old }, new PasswordOutput(), (output, send, end) => {
    if (typed === 0) { typed = 1; send(SET_LINE); }
    else if (typed === 1 && output.wanted) { typed = 2; onSent(); send(`${password}\n`); }
    if (output.end !== null) end(output.end ? new Error(`${REFUSED_BY_VM} ${output.end}`) : undefined);
  }, { ...LIMITS, signal });
}

/** Logs in and out again. */
const tryPassword = (api: Api, vmId: string, password: string, signal: AbortSignal) =>
  hiddenTerminal(api, vmId, { username: "root", password }, new PasswordOutput(), (_, __, end) => end(), { ...LIMITS, signal });

/** Then it surely has the old one still. */
export const REFUSED_BY_VM = "The VM refused the new password:";
export const SAVED_IS_WRONG = "The saved password doesn't open this VM. Enter the current one.";
export const NONE_SAVED = "No password is saved for this VM. Enter the current one.";

export interface PasswordChange {
  password: string;
  /** The VM has it already, or may have it: an earlier try got that far. */
  maybeSet: boolean;
  /** Its owner set it inside the VM: never set it, only save it. */
  onlySave: boolean;
  /** Typed by the owner. Without it, the wallet unlocks the saved one. */
  current?: string;
}

/** `onSent` gets the password that the VM had, from the moment on when it may have the new one. */
export async function changePassword(
  api: Api, vmId: string, { password, maybeSet, onlySave, current }: PasswordChange,
  signMessage: (message: string) => Promise<string>, onStep: (step: string) => void, onSent: (old: string) => void, signal: AbortSignal,
): Promise<void> {
  // Signed first and once: nothing in the VM changes if the wallet says no.
  onStep("Confirm in your wallet.");
  const signature = await signMessage(ENCRYPTION_MESSAGE);
  const signed = () => Promise.resolve(signature);

  let works = false;
  if (onlySave || maybeSet) {
    onStep("Logging in to the VM with the new password.");
    try {
      await tryPassword(api, vmId, password, signal);
      works = true;
    } catch (e) {
      if (onlySave || (e as Error).message !== WRONG_LOGIN) throw e;
    }
  }
  if (!works) {
    const old = current ?? await revealPassword(api, vmId, signed).catch((e: Error) => {
      throw e.message === NOT_SAVED ? new Error(NONE_SAVED) : e;
    });
    onStep("Changing the password in the VM.");
    await setPassword(api, vmId, old, password, () => onSent(old), signal).catch((e: Error) => {
      throw e.message === WRONG_LOGIN && current == null ? new Error(SAVED_IS_WRONG) : e;
    });
    onStep("Logging in with the new password.");
    await tryPassword(api, vmId, password, signal);
  }
  onStep("Saving it for your wallet.");
  await saveEncryptedPassword(api, vmId, password, signed);
}
