import { Link } from "react-router-dom";
import type { Api } from "../../api/client";
import { useConnectedAccount } from "../profile/connectedAccount";
import { useEarn } from "./useEarn";

/** Below "Buy credits". Shows nothing on a server that gives no credits. */
export function EarnLink({ api, onClick }: { api: Api; onClick?: () => void }) {
  const { data } = useEarn(api);
  const { data: account } = useConnectedAccount(api);
  if (!data?.claims.length && !data?.invite && !account?.credits) return null;
  return <Link className="btn-ghost" to="/earn" onClick={onClick} style={{ width: "100%", justifyContent: "center" }}>Earn credits</Link>;
}
