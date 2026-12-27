import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { credits, type DepositInfoResponse } from "./useBalance";
import { addUsdcToWallet } from "./paymentClient";
import { Details, type DetailRow } from "./Details";

// Where credits are paid to and on which network. Closed until somebody wants to
// check it; shown on the Wallet page and in the Buy credits window.

const cancelled = (e: unknown) => ["ACTION_REJECTED", 4001].includes((e as { code?: string | number })?.code ?? "");

export function PaymentDetails({ info, payTo, symbol }: { info: DepositInfoResponse; payTo: string; symbol: string }) {
  const { wallet, getSigner } = useAuth();
  const [note, setNote] = useState("");
  const explorer = (address: string) => (address && info.explorerUrl ? `${info.explorerUrl}/address/${address}` : undefined);

  const rows: DetailRow[] = [
    { label: "Paid to", value: payTo || "—", href: explorer(payTo) },
    { label: "Network", value: info.chainName },
    { label: "Token", value: `${symbol} ${info.usdcTokenAddress}`, href: explorer(info.usdcTokenAddress) },
    { label: "Smallest purchase", value: credits(info.minDeposit) },
    { label: "Confirmations", value: info.requiredConfirmations },
  ];

  async function addToken() {
    setNote("");
    try {
      const added = await addUsdcToWallet(await getSigner(), info, symbol);
      setNote(added ? `${symbol} added to your wallet.` : `${symbol} may already be in your wallet.`);
    } catch (e) {
      setNote(cancelled(e) ? "Cancelled in wallet." : (e as Error).message || `Couldn't add ${symbol}.`);
    }
  }

  return (
    <Details summary="Payment details" rows={rows} note={note} action={wallet.kind === "connected" && (
      <button type="button" className="btn-ghost" style={{ fontSize: "var(--text-sm)" }} onClick={addToken}>Show {symbol} in my wallet</button>
    )} />
  );
}
