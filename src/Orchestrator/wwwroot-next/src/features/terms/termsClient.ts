import type { Api } from "../../api/client";
import { classifyWalletError } from "../../api/errors";

// Terms of Service acceptance. The server refuses tenant deploys and community
// template authoring until the wallet has signed the CURRENT terms; it is the
// authority. This is only the client half of that handshake.

export interface TermsStatus { version: string; hash: string; accepted: boolean }
export interface TermsDocument { version: string; hash: string; text: string }

/** The two signer methods acceptance needs (an ethers Signer satisfies it). */
export interface TermsSigner {
  getAddress(): Promise<string>;
  signMessage(message: string): Promise<string>;
}

export const fetchTermsStatus = (api: Api) => api<TermsStatus>("/api/tos/status");
export const fetchTerms = (api: Api) => api<TermsDocument>("/api/tos");

/**
 * MUST match TosService.BuildAcceptanceMessage byte for byte: the server rebuilds
 * this text itself and checks the signature against it. `wallet` must be the
 * checksum-cased address, which is what signer.getAddress() returns.
 */
export function buildAcceptanceMessage(
  wallet: string, version: string, hash: string, timestamp: number
): string {
  return (
    "DeCloud Terms of Service Acceptance\n" +
    `Wallet: ${wallet}\n` +
    `Version: ${version}\n` +
    `Hash: ${hash}\n` +
    `Timestamp: ${timestamp}`
  );
}

/** Sign the given terms and record the acceptance. Throws an AppError; a wallet
 *  rejection has kind "cancel". */
export async function acceptTerms(api: Api, signer: TermsSigner, doc: TermsDocument): Promise<void> {
  const timestamp = Math.floor(Date.now() / 1000);
  let signature: string;
  try {
    const wallet = await signer.getAddress();
    signature = await signer.signMessage(buildAcceptanceMessage(wallet, doc.version, doc.hash, timestamp));
  } catch (e) {
    throw classifyWalletError(e);
  }
  await api<TermsStatus>("/api/tos/accept", {
    method: "POST",
    body: JSON.stringify({ version: doc.version, hash: doc.hash, timestamp, signature }),
  });
}
