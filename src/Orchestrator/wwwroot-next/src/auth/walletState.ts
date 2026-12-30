// The ONLY module that talks to AppKit/ethers. Maps AppKit account/chain events to
// our small WalletState and lazily acquires the ethers signer (needed after a
// session-restore where no fresh connect happened — mirrors app.js getReadySigner).
import "./bufferGlobal";
import { createAppKit } from "@reown/appkit";
import { EthersAdapter } from "@reown/appkit-adapter-ethers";
import { polygonAmoy, polygon, mainnet, arbitrum, type AppKitNetwork } from "@reown/appkit/networks";
import { BrowserProvider, type Signer } from "ethers";
import type { WalletState } from "./types";
import { classifyWalletError } from "../api/errors";

const PROJECT_ID =
    (import.meta.env.VITE_WALLETCONNECT_PROJECT_ID as string) || "708cede4d366aa77aead71dbc67d8ae5";

const metadata = {
    name: "DeCloud",
    description: "Decentralized Cloud Computing Platform",
    url: window.location.origin,
    icons: [`${window.location.origin}/favicon.ico`],
};

export interface WalletAdapter {
    getState(): WalletState;
    subscribe(onChange: (state: WalletState) => void): () => void;
    connect(): Promise<void>;
    disconnect(): Promise<void>;
    switchChain(chainId: number): Promise<void>;
    signMessage(message: string): Promise<string>;
    /** Ethers signer for on-chain writes (buying credits, withdrawing earnings). Re-acquired on account switch. */
    getSigner(): Promise<Signer>;
}

export function createWalletAdapter(siweConfig: unknown, network: AppKitNetwork): WalletAdapter {
    const modal = createAppKit({
        adapters: [new EthersAdapter()],
        // The server's network first: AppKit moves a connecting wallet to it. The others are
        // listed so that a signed-in user whose wallet changes chain keeps the app and our
        // banner; AppKit covers the page with its own switch window on a chain it isn't given.
        networks: [network, ...[polygonAmoy, polygon, mainnet, arbitrum].filter((n) => n.id !== network.id)],
        projectId: PROJECT_ID,
        metadata,
        siweConfig: siweConfig as never,
        features: { analytics: false, email: false, socials: [], swaps: false, onramp: false },
    });

    let signer: Awaited<ReturnType<BrowserProvider["getSigner"]>> | null = null;
    let lastAddress: string | null = null;
    const unsubscribers: Array<() => void> = [];

    const chainId = (): number => {
        try {
            return Number((modal as any).getChainId?.()) || Number(network.id);
        } catch {
            return Number(network.id);
        }
    };

    function readState(): WalletState {
        const address = (modal as any).getAddress?.();
        if (!address) return { kind: "disconnected" };
        return { kind: "connected", address, chainId: chainId() };
    }

    async function ensureSigner() {
        if (signer) return signer;
        const provider = (modal as any).getWalletProvider?.();
        if (!provider) throw new Error("Wallet not connected");
        signer = await new BrowserProvider(provider).getSigner();
        return signer;
    }

    return {
        getState: readState,

        subscribe(onChange) {
            const unsub = (modal as any).subscribeAccount((account: { isConnected?: boolean; address?: string }) => {
                if (account.isConnected && account.address) {
                    if (lastAddress !== account.address) {
                        lastAddress = account.address;
                        signer = null; // new address → re-acquire signer (also the account-switch trigger)
                        void ensureSigner().catch(() => { });
                    }
                } else if (!account.isConnected) {
                    lastAddress = null;
                    signer = null;
                }
                onChange(readState());
            });
            unsubscribers.push(unsub);
            return () => {
                unsubscribers.forEach((u) => u());
                unsubscribers.length = 0;
            };
        },

        connect: async () => {
            await (modal as any).open();
        },
        disconnect: async () => {
            await (modal as any).disconnect();
        },
        switchChain: async (id) => {
            await (modal as any).switchNetwork?.({ id });
        },

        async signMessage(message) {
            try {
                const s = await ensureSigner();
                return await s.signMessage(message);
            } catch (e) {
                throw classifyWalletError(e);
            }
        },

        getSigner: ensureSigner,
    };
}