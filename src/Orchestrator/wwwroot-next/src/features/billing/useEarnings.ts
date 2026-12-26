import { useQuery } from "@tanstack/react-query";
import { formatUnits } from "ethers";
import { useAuth } from "../../auth/AuthProvider";
import type { DepositInfoResponse } from "./useBalance";
import { WrongNetwork, readEarnings } from "./paymentClient";

/** What the connected wallet earned, read from the contracts themselves. */
export function useEarnings(info: DepositInfoResponse | undefined) {
  const { wallet, getSigner } = useAuth();
  const connected = wallet.kind === "connected";
  return useQuery({
    queryKey: ["onchain-balances", "earnings", info?.payoutContractAddress, info?.escrowContractAddress, connected ? wallet.address : null, connected ? wallet.chainId : null],
    queryFn: async () => readEarnings(await getSigner(), info!),
    enabled: !!info && connected,
    staleTime: 20_000,
    retry: (failures, error) => failures < 1 && !(error instanceof WrongNetwork),
  });
}

/** Two decimals, rounded down so that it never promises more than there is; every digit under a cent. */
export function unitsText(units: bigint, decimals: number): string {
  const cent = 10n ** BigInt(decimals - 2);
  if (units > 0n && units < cent) return formatUnits(units, decimals);
  return Number(formatUnits(units - (units % cent), decimals)).toFixed(2);
}
