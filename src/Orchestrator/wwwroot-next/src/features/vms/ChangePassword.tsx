import { useEffect, useRef, useState } from "react";
import * as Dialog from "@radix-ui/react-dialog";
import { useAuth } from "../../auth/AuthProvider";
import { useTemplate } from "../deploy/useDeploy";
import { CopyButton } from "../direct-access/CopyButton";
import { changePassword, NONE_SAVED, passwordProblem, REFUSED_BY_VM, SAVED_IS_WRONG, suggestPassword } from "./changePassword";
import { WRONG_LOGIN } from "./fileConnection";
import type { VmDetail } from "./useVms";
import { normalizeStatus } from "./vmStatus";
import "./changePassword.css";

/** For the VM's owner: a button, and the window behind it. */
export function ChangePassword({ vm }: { vm: VmDetail }) {
  const [open, setOpen] = useState(false);
  const running = normalizeStatus(vm.status) === "Running";
  return (
    <>
      <button type="button" className="btn-ghost" disabled={!running} onClick={() => setOpen(true)}
        title={running ? undefined : "The VM must be running"}>Change password</button>
      {open && <PasswordWindow vm={vm} onClose={() => setOpen(false)} />}
    </>
  );
}

function PasswordWindow({ vm, onClose }: { vm: VmDetail; onClose: () => void }) {
  const { api, signMessage } = useAuth();
  const template = useTemplate(api, vm.templateId ?? "");
  const [password, setPassword] = useState(suggestPassword);
  const [onlySave, setOnlySave] = useState(false);
  const [current, setCurrent] = useState<string | null>(null); // null: the saved one is used
  const [old, setOld] = useState<string | null>(null);          // set: the VM may have the new one
  const [step, setStep] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [done, setDone] = useState(false);
  const work = useRef<AbortController | null>(null);
  useEffect(() => () => work.current?.abort(), []);

  const maybeSet = old !== null;
  // The plain VM has no app with a password of its own.
  const hasApp = !!template.data && template.data.slug !== "platform-general";

  async function run() {
    const wrong = passwordProblem(password, onlySave) ?? (!onlySave && current === "" ? "Enter the current password." : null);
    setProblem(wrong);
    if (wrong) return;
    const { signal } = (work.current = new AbortController());
    try {
      await changePassword(api, vm.id, { password, maybeSet, onlySave, current: current ?? undefined },
        signMessage, setStep, setOld, signal);
      setDone(true);
    } catch (e) {
      if (signal.aborted) return;
      const { message } = e as Error;
      if (message === SAVED_IS_WRONG || message === NONE_SAVED) setCurrent("");
      if (message.startsWith(REFUSED_BY_VM)) setOld(null);
      setProblem(message);
    }
    setStep(null);
  }

  function close() {
    if (step) return; // it ends by itself within a minute
    if (maybeSet && !done && !window.confirm("The VM may have the new password already, and it isn't saved. Did you write it down?")) return;
    onClose();
  }

  return (
    <Dialog.Root open onOpenChange={(open) => { if (!open) close(); }}>
      <Dialog.Portal>
        <Dialog.Overlay className="dialog-overlay" />
        <Dialog.Content className="dialog-content password-window" onInteractOutside={(e) => e.preventDefault()}>
          {done ? (
            <>
              <Dialog.Title>{onlySave ? "Password saved" : "Password changed"}</Dialog.Title>
              <Dialog.Description>We logged in with the new password to check it, and saved it encrypted for your wallet.</Dialog.Description>
              <div className="password-shown"><code>{password}</code><CopyButton text={password} /></div>
              {hasApp && old !== null && (
                <div className="password-note">
                  The app from the template keeps its own password. If you never changed it there, it is still the VM's first one.
                  Until now the VM had this one, and it isn't saved any more:
                  <div className="password-shown"><code>{old}</code><CopyButton text={old} /></div>
                </div>
              )}
              <div className="password-buttons"><button type="button" className="btn-primary" onClick={onClose}>Done</button></div>
            </>
          ) : (
            <form onSubmit={(e) => { e.preventDefault(); void run(); }}>
              <Dialog.Title>Change password</Dialog.Title>
              <Dialog.Description>For logging in to <strong>{vm.name}</strong> as root: terminal, files and SSH.</Dialog.Description>
              <div className="password-new">
                <label className="field">
                  <span>{onlySave ? "The password you set" : "New password (at least 12 characters)"}</span>
                  <input type="text" className="mono" value={password} disabled={!!step || maybeSet} autoComplete="off" spellCheck={false} autoCapitalize="off"
                    onChange={(e) => setPassword(e.target.value)} />
                </label>
                {!onlySave && <button type="button" className="btn-ghost" disabled={!!step || maybeSet} onClick={() => setPassword(suggestPassword())}>Suggest another</button>}
              </div>
              {current !== null && !onlySave && (
                <label className="field">
                  <span>Current password</span>
                  <input type="password" value={current} disabled={!!step} autoComplete="off" onChange={(e) => setCurrent(e.target.value)} />
                </label>
              )}
              {!maybeSet && (
                <label className="password-check">
                  <input type="checkbox" checked={onlySave} disabled={!!step}
                    onChange={(e) => { setOnlySave(e.target.checked); setPassword(e.target.checked ? "" : suggestPassword()); setProblem(null); }} />
                  I already changed it inside the VM. Only save it here.
                </label>
              )}
              {problem && (
                <p role="alert" className="password-problem">
                  {maybeSet ? `The VM may have the new password already, but it isn't saved yet. Write it down and try again. ${problem}`
                    : problem === WRONG_LOGIN ? "The VM doesn't accept this password." : problem}
                </p>
              )}
              <p role="status">{step ? `${step} Keep this window open.` : "Your wallet asks you to sign. It costs nothing."}</p>
              <div className="password-buttons">
                <button type="button" className="btn-ghost" disabled={!!step} onClick={close}>Cancel</button>
                <button type="submit" className="btn-primary" disabled={!!step}>
                  {step ? "Working…" : maybeSet ? "Try again" : onlySave ? "Check and save" : "Change password"}
                </button>
              </div>
            </form>
          )}
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
