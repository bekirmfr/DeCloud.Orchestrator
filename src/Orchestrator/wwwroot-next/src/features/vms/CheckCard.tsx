import { useEffect, useRef, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import { CopyButton } from "../direct-access/CopyButton";
import { runCheck } from "./checkSession";
import { ConnectForm, type Login } from "./ConnectForm";
import type { VmDetail } from "./useVms";
import { advice, canCheck, diskText, memoryText, newLine, processorText, useNewCheck } from "./vmCheck";
import { revealPassword } from "./walletPassword";
import "./export.css";

/** Lets the owner test from inside whether the VM gets what was rented. */
export function CheckCard({ vm }: { vm: VmDetail }) {
  const { api, wallet, signMessage } = useAuth();
  const qc = useQueryClient();
  const isOwner = wallet.kind === "connected" && wallet.address.toLowerCase() === vm.ownerId?.toLowerCase();
  const start = useNewCheck(api, vm.id);
  // On another node it says nothing about this one.
  const check = vm.lastCheck?.nodeId === vm.nodeId ? vm.lastCheck : null;
  // The result that was there before belongs to an earlier check.
  const before = start.variables;
  const waiting = !!start.data && (check?.checkedAt ?? null) === before;

  // Nothing announces the result, so look for it while the owner waits, until the line has expired.
  const { reset } = start;
  useEffect(() => {
    if (!waiting) return;
    const look = setInterval(() => void qc.invalidateQueries({ queryKey: ["vm", vm.id] }), 5_000);
    const expire = setTimeout(reset, 15 * 60_000);
    return () => { clearInterval(look); clearTimeout(expire); };
  }, [waiting, reset, qc, vm.id]);

  const [step, setStep] = useState<string | null>(null); // what is going on, while a check runs
  const [problem, setProblem] = useState<string | null>(null);
  const [askLogin, setAskLogin] = useState(false);
  const session = useRef<AbortController | null>(null);
  useEffect(() => () => session.current?.abort(), []);

  /** Without a login, the wallet unlocks the password that was saved when the VM was made. */
  async function run(login?: Login) {
    const { signal } = (session.current = new AbortController());
    setProblem(null);
    let loggedIn = false;
    try {
      if (!login) {
        setStep("Confirm in your wallet to unlock this VM's password.");
        login = { username: "root", password: await revealPassword(api, vm.id, signMessage) };
        if (signal.aborted) return;
      }
      setStep("Logging in to the VM.");
      await runCheck(api, vm.id, login, () => { loggedIn = true; return newLine(api, vm.id); },
        (what) => setStep(`Testing the ${what}.`), signal);
      setAskLogin(false);
      await qc.invalidateQueries({ queryKey: ["vm", vm.id] });
    } catch (e) {
      if (signal.aborted) return;
      setProblem((e as Error).message);
      setAskLogin(!loggedIn);
    }
    setStep(null);
  }

  if (!isOwner || (!canCheck(vm) && !check)) return null;
  const todo = check && advice(check);

  return (
    <section className="export-card" aria-label="Check this VM">
      <h2>Check this VM</h2>
      {check ? (
        <>
          <dl>
            <dt>Processor</dt><dd>{processorText(check)}</dd>
            <dt>Memory</dt><dd>{memoryText(check)}</dd>
            <dt>Disk</dt><dd>{diskText(check)}</dd>
            <dt>Checked</dt><dd>{new Date(check.checkedAt).toLocaleString()}</dd>
          </dl>
          {todo ? <p role="alert" className="export-error">{todo}</p> : <p>This VM gets what you rent.</p>}
        </>
      ) : (
        <p>Test from inside whether this VM gets the processor and memory you rent.</p>
      )}
      {waiting ? (
        <>
          <p>Paste this line into your terminal in the VM within 15 minutes. It works once, and the result shows up here about a minute later.</p>
          <pre>{start.data!.command}</pre>
          <CopyButton text={start.data!.command} />
          <p>For that minute the test uses all of the VM's processor and most of its free memory.</p>
        </>
      ) : step ? (
        <p role="status">{step} This takes about a minute and uses all of the VM's processor and most of its free memory. Keep this page open.</p>
      ) : canCheck(vm) && (
        <>
          {problem && <p role="alert" className="export-error">{problem}</p>}
          {askLogin && <ConnectForm via="SSH" last={null} onConnect={(login) => void run(login)} />}
          <div className="export-buttons">
            {!askLogin && <button type="button" className="btn-ghost" onClick={() => void run()}>{check ? "Check again" : "Check this VM"}</button>}
            <button type="button" className="btn-ghost" disabled={start.isPending} onClick={() => start.mutate(check?.checkedAt ?? null)}>
              Use my own terminal
            </button>
          </div>
        </>
      )}
      {start.error && <p role="alert" className="export-error">{start.error.message}</p>}
    </section>
  );
}
