import { useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";
import { mayHaveShortPassword, sshCommand, useDirectAccessInfo, useQuickAddService } from "../direct-access/useDirectAccess";
import type { VmDetail } from "./useVms";
import { normalizeStatus } from "./vmStatus";
import { webAddresses } from "./webAddresses";
import "./connect.css";

function CopyIcon({ text, what }: { text: string; what: string }) {
  const [copied, setCopied] = useState(false);
  async function copy() {
    try {
      await navigator.clipboard.writeText(text);
      setCopied(true);
      setTimeout(() => setCopied(false), 1200);
    } catch {
      /* clipboard blocked: the value is still on screen */
    }
  }
  return (
    <button type="button" className={`connect-copy${copied ? " is-copied" : ""}`} onClick={copy} title={copied ? "Copied" : "Copy"} aria-label={copied ? "Copied" : `Copy ${what}`}>
      <svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
        {copied ? <path d="m5 12.5 4.5 4.5L19 7.5" /> : <><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4V5a1 1 0 0 1 1-1h10v1" /></>}
      </svg>
    </button>
  );
}

function ConnectRow({ name, copy, what = name, children }: { name: string; copy?: string | null; what?: string; children: ReactNode }) {
  return (
    <div className="connect-row">
      <span>{name}</span>
      <span className="connect-value">{copy && <CopyIcon text={copy} what={what.toLowerCase()} />}{children}</span>
    </div>
  );
}

/** The command for the owner's own terminal, straight to the VM's node; closing is done under "Ports & direct access". */
function SshRow({ api, vm, running }: { api: Api; vm: VmDetail; running: boolean }) {
  const info = useDirectAccessInfo(api, vm.id);
  const open = useQuickAddService(api, vm.id);
  const command = info.data && sshCommand(info.data);
  const isOpen = info.data?.portMappings.some((m) => m.vmPort === 22);
  const error = (info.error ?? open.error) as AppError | null;

  function onOpen() {
    if (mayHaveShortPassword(vm.createdAt, !!vm.spec.sshKeyOnly) &&
        !window.confirm("This VM may have an older, short password that is easy to guess. Set a longer one with passwd in the VM first. Open SSH to the internet now?")) return;
    open.mutate("ssh");
  }

  return (
    <ConnectRow name="SSH" copy={command} what="SSH command">
      {command ? command
        : info.isLoading ? "…"
        : info.error ? null
        : isOpen ? "open, address not known yet"
        : running ? (
          <button type="button" className="connect-open" disabled={open.isPending} onClick={onOpen} title="Opens the VM’s SSH port to the internet">
            {open.isPending ? "Opening…" : "Open SSH"}
          </button>
        ) : "closed"}
      {error && <span role="alert" style={{ display: "block", color: "var(--danger)" }}>{error.message ?? "That didn’t work."}</span>}
    </ConnectRow>
  );
}

/** Every way to reach the VM, one line each. */
export function ConnectCard({ api, vm }: { api: Api; vm: VmDetail }) {
  const running = normalizeStatus(vm.status) === "Running";
  const { privateIp, hostname } = vm.networkConfig ?? {};
  return (
    <>
      {webAddresses(vm.ingressConfig).map(({ host, pending }, i) => (
        <ConnectRow key={host} name={i === 0 ? "Web address" : ""} what="web address" copy={pending ? null : `https://${host}`}>
          {pending ? <>{host} (<Link to="domains">not set up yet</Link>)</>
            : running ? <a href={`https://${host}`} target="_blank" rel="noopener noreferrer">{host} ↗</a>
            : host}
        </ConnectRow>
      ))}
      <SshRow api={api} vm={vm} running={running} />
      <ConnectRow name="Private IP" copy={privateIp}>{privateIp ?? "—"}</ConnectRow>
      {hostname && <ConnectRow name="Hostname" copy={hostname}>{hostname}</ConnectRow>}
    </>
  );
}
