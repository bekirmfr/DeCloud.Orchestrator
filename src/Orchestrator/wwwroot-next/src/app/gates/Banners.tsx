import { useAuth } from "../../auth/AuthProvider";
import { useDepositInfo } from "../../features/billing/useBalance";
import { isSuspended, useProfile } from "../../features/profile/useProfile";

// In-app banner: session shown from last-known data, unverifiable (degraded).
export function StaleBanner() {
  return (
    <div role="status" style={{ background: "var(--warning-soft)", color: "var(--warning)", padding: "8px 16px" }}>
      Reconnecting — showing last-known data.
    </div>
  );
}

// In-app banner: wrong chain. App still works; fund/escrow actions are gated.
export function NetworkBanner() {
  const { api, switchToExpectedChain } = useAuth();
  const { data: info } = useDepositInfo(api);
  return (
    <div role="status" style={{ background: "var(--accent-soft)", color: "var(--text-accent)", padding: "8px 16px" }}>
      Wrong network — switch to {info?.chainName} to fund or deploy.{" "}
      <button className="link" onClick={() => void switchToExpectedChain()}>
        Switch
      </button>
    </div>
  );
}

// In-app banner: the account is suspended. The reason is not shown (nor sent by the server).
export function SuspendedBanner() {
  const { api } = useAuth();
  const { data: profile } = useProfile(api);
  if (!isSuspended(profile)) return null;
  return (
    <div role="status" style={{ background: "var(--warning-soft)", color: "var(--warning)", padding: "8px 16px" }}>
      Your account is suspended. You can still see your data, but you can't create or start VMs.
    </div>
  );
}
