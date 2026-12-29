import type { Api } from "../../api/client";
import type { AppError } from "../../api/errors";
import { useProfile } from "../profile/useProfile";
import { CopyButton } from "./CopyButton";
import { sshCommand, useDirectAccessInfo, useQuickAddService, useRemovePort } from "./useDirectAccess";

const SSH_PORT = 22;

// VMs made before this day may still have one of the short passwords that a program can guess.
const LONG_PASSWORDS_SINCE = Date.parse("2027-01-01");

/** SSH from the owner's own terminal, straight to the VM's node: opens port 22 and gives the command. */
export function SshAccess({ api, vmId, running, createdAt, keyOnly }: { api: Api; vmId: string; running: boolean; createdAt: string; keyOnly: boolean }) {
  const info = useDirectAccessInfo(api, vmId);
  const open = useQuickAddService(api, vmId);
  const close = useRemovePort(api, vmId);
  const command = info.data && sshCommand(info.data);
  const isOpen = info.data?.portMappings.some((m) => m.vmPort === SSH_PORT);
  // New VMs get the account's keys, running ones don't.
  const hasNewerKey = useProfile(api).data?.sshKeys?.some((k) => Date.parse(k.createdAt) > Date.parse(createdAt));
  const error = (info.error ?? open.error ?? close.error) as AppError | null;
  const small = { color: "var(--text-secondary)", fontSize: "var(--text-sm)" };

  function onClose() {
    if (!window.confirm("Close SSH? The command stops working, and a new one is made when you open it again.")) return;
    open.reset();
    close.mutate(SSH_PORT);
  }

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 10, padding: "10px 0" }}>
      {info.isLoading ? <p style={small}>Loading…</p> : isOpen ? (
        <>
          <p style={small}>{command ? `Run this in your own terminal and log in with your SSH key${keyOnly ? "" : " or the VM’s password"}:` : "SSH is open, but its address is not known yet. Try again in a minute."}</p>
          {command && <code style={{ fontFamily: "var(--font-mono)", fontSize: 12.5, padding: "8px 10px", background: "var(--surface-2)", borderRadius: "var(--radius-sm)", overflowWrap: "anywhere" }}>
            {command}
          </code>}
          {command && hasNewerKey && (
            <p style={small}>
              You added an SSH key after this VM was made. To put it in, {keyOnly
                ? <>open the terminal on this page and add the key to <code>~/.ssh/authorized_keys</code></>
                : <>run <code style={{ overflowWrap: "anywhere" }}>{command.replace("ssh ", "ssh-copy-id ")}</code></>}.
            </p>
          )}
          <div style={{ display: "flex", gap: 8 }}>
            {command && <CopyButton text={command} label="Copy command" />}
            <button type="button" className="btn-ghost" style={{ padding: "2px 8px", fontSize: 12 }} onClick={onClose} disabled={close.isPending}>
              {close.isPending ? "Closing…" : "Close SSH"}
            </button>
          </div>
        </>
      ) : info.data && (
        <>
          <p style={small}>Log in from your own terminal, directly to the VM. Its SSH port is then open to the internet.</p>
          <button type="button" className="btn-primary" style={{ alignSelf: "start" }} disabled={!running || open.isPending}
            onClick={() => { close.reset(); open.mutate("ssh"); }}>
            {open.isPending ? "Opening…" : "Open SSH"}
          </button>
          {!running && <p style={small}>The VM has to run first.</p>}
        </>
      )}
      {Date.parse(createdAt) < LONG_PASSWORDS_SINCE && info.data && (
        <p style={{ color: "var(--warning)", fontSize: "var(--text-sm)" }}>
          This VM may have an older, short password. Set a longer one with <code>passwd</code> in the VM {isOpen ? "now" : "first"}.
        </p>
      )}
      {error && <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{error.message ?? "That didn’t work."}</p>}
    </div>
  );
}
