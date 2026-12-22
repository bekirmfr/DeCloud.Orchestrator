import { useAuth } from "../../auth/AuthProvider";
import { GateScreen } from "./GateScreen";

// Full-screen gate: no wallet connected.
export function ConnectGate() {
  const { connect } = useAuth();
  return (
    <GateScreen title="Sign in with your wallet">
      <p>
        Your wallet is your account. After you connect it, you sign a message to prove it is yours. Signing in costs
        nothing and moves no money.
      </p>
      <button className="btn-primary" onClick={() => void connect()}>
        Connect wallet
      </button>
    </GateScreen>
  );
}
