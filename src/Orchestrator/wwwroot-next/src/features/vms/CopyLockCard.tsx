import { useAuth } from "../../auth/AuthProvider";
import { useProfile } from "../profile/useProfile";
import { useGiveLock, useOpenCopies, useWaitingLocks } from "./copyLocks";
import type { CopyReaders, VmDetail } from "./useVms";

const small = { color: "var(--text-secondary)", fontSize: "var(--text-sm)", margin: "8px 0" };

/** On the Copies card: who can read the copies, and the owner's own lock if it is missing. */
export function CopyReadersNote({ readers }: { readers?: CopyReaders | null }) {
  const { api, signMessage } = useAuth();
  const { data: profile } = useProfile(api);
  const give = useGiveLock(api, signMessage);

  if (!readers) return null;
  if (readers === "Holders") return <p style={small}>Not encrypted yet: the nodes that keep the copies can read them.</p>;
  if (readers === "OrchestratorAndOwner") return <p style={small}>Encrypted. DeCloud and your wallet can open them, the nodes that keep them can't.</p>;
  return (
    <>
      <p style={small}>Encrypted. DeCloud can open them, the nodes that keep them can't.</p>
      {profile?.walletOpensCopies === true && <p style={small}>Your wallet can open them too once they are copied again.</p>}
      {profile?.walletOpensCopies === false && (
        <>
          <button type="button" className="btn-ghost" disabled={give.isPending} onClick={() => give.mutate()}>
            {give.isPending ? "Sign in wallet…" : "Let my wallet open them too"}
          </button>
          <p style={small}>Then you hold your own key to them and don't depend on ours. Your VMs' disks are copied again once.</p>
        </>
      )}
      {give.error && <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{give.error.message}</p>}
    </>
  );
}

/** On the VM's page while it comes back from copies that only the owner's wallet can open. */
export function OpenCopies({ vm }: { vm: VmDetail }) {
  const { api, signMessage } = useAuth();
  const { data: locks } = useWaitingLocks(api, vm);
  const open = useOpenCopies(api, vm.id, signMessage);

  if (!locks?.length) return null;
  return (
    <section className="migration-card" aria-label="Open the copies">
      <h2>Your VM waits for your wallet</h2>
      <p>It can come back from its copies, but only your wallet can open them. Signing costs nothing, and the VM starts by itself afterwards.</p>
      <div className="migration-buttons">
        <button type="button" className="btn-primary" disabled={open.isPending} onClick={() => open.mutate(locks)}>
          {open.isPending ? "Sign in wallet…" : "Open the copies"}
        </button>
      </div>
      {open.error && <p role="alert" className="migration-error">{open.error.message}</p>}
    </section>
  );
}
