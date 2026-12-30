import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import { CopyButton } from "../direct-access/CopyButton";
import type { VmDetail } from "./useVms";
import { advice, canCheck, diskText, memoryText, processorText, useNewCheck } from "./vmCheck";
import "./export.css";

/** Lets the owner test from inside whether the VM gets what was rented. */
export function CheckCard({ vm }: { vm: VmDetail }) {
  const { api, wallet } = useAuth();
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
          <p>Paste this line into the VM's terminal within 15 minutes. It works once, and the result shows up here about a minute later.</p>
          <pre>{start.data!.command}</pre>
          <CopyButton text={start.data!.command} />
          <p>For that minute the test uses all of the VM's processor and most of its free memory.</p>
        </>
      ) : canCheck(vm) && (
        <button type="button" className="btn-ghost" disabled={start.isPending} onClick={() => start.mutate(check?.checkedAt ?? null)}>
          {check ? "Check again" : "Check this VM"}
        </button>
      )}
      {start.error && <p role="alert" className="export-error">{start.error.message}</p>}
    </section>
  );
}
