import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import type { SocialAccount } from "../../auth/walletState";
import { providerName } from "../../features/profile/connectedAccount";
import { ProviderLogo } from "../../features/profile/ProviderLogo";
import { GateScreen } from "./GateScreen";

function WalletIcon() {
  return (
    <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden style={{ flex: "none" }}>
      <path d="M18 7V5a1.5 1.5 0 0 0-1.5-1.5H5.5a2 2 0 0 0 0 4H19A1.5 1.5 0 0 1 20.5 9v10a1.5 1.5 0 0 1-1.5 1.5H5.5a2 2 0 0 1-2-2v-13" />
      <path d="M20.5 11.5H17a2.25 2.25 0 0 0 0 4.5h3.5" />
      <path d="M17 13.75h.01" strokeWidth="2.4" />
    </svg>
  );
}

// Full-screen gate: no wallet connected.
export function ConnectGate() {
  const { connect, socialAccounts, connectSocialAccount } = useAuth();
  const [error, setError] = useState<string | null>(null);

  async function onSocial(account: SocialAccount) {
    setError(null);
    try {
      await connectSocialAccount(account);
    } catch (e) {
      // Closing the window is a choice, not a fault.
      if ((e as Error).message !== "Popup closed") setError(`Signing in with ${providerName(account)} didn't work. Please try again.`);
    }
  }

  return (
    <GateScreen title="Sign in to DeCloud">
      {socialAccounts.length > 0 && (
        <>
          <p>No wallet? Use one of these accounts. The wallet service Reown then makes a wallet for you and looks after its key.</p>
          {socialAccounts.map((a) => (
            <button key={a} type="button" className="btn-ghost gate-choice" onClick={() => void onSocial(a)}>
              <ProviderLogo of={a} /> Continue with {providerName(a)}
            </button>
          ))}
          {error && <p role="alert" style={{ color: "var(--danger)" }}>{error}</p>}
          <p className="gate-or">or</p>
        </>
      )}
      <button type="button" className="btn-primary gate-choice" onClick={() => void connect()}>
        <WalletIcon /> Connect a wallet
      </button>
      <p>Your wallet is your account. You sign a message to prove it is yours. That costs nothing and moves no money.</p>
    </GateScreen>
  );
}
