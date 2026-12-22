import { useAuth } from "../../auth/AuthProvider";
import { GateScreen } from "./GateScreen";

// Full-screen gate: wallet present but no valid session, OR the connected address
// differs from the session (fail closed — sign in AS THE NEW ADDRESS).
export function ReauthGate({ reason }: { reason: "auth" | "address-mismatch" }) {
  const { signIn } = useAuth();
  const mismatch = reason === "address-mismatch";
  return (
    <GateScreen title={mismatch ? "Wallet changed, sign in again" : "Sign in"}>
      <p>
        {mismatch
          ? "You're connected with a different address. Sign in to continue as it."
          : "Your wallet is connected. Sign a message to prove it is yours. It costs nothing."}
      </p>
      <button className="btn-primary" onClick={() => void signIn()}>
        Sign in
      </button>
    </GateScreen>
  );
}
