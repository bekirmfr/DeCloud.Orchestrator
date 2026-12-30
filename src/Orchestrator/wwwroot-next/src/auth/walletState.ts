// The ONLY module that talks to AppKit/ethers. Maps AppKit account/chain events to
// our small WalletState and lazily acquires the ethers signer (needed after a
// session-restore where no fresh connect happened — mirrors app.js getReadySigner).
import "./bufferGlobal";
import { createAppKit } from "@reown/appkit";
import { ConnectorController, ConnectorControllerUtil } from "@reown/appkit-controllers";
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

/** Accounts that people without a wallet can sign in with. Reown then makes a wallet for them. */
export type SocialAccount = "google" | "github";
const SOCIAL_ACCOUNTS: SocialAccount[] = ["google", "github"];

export interface WalletAdapter {
    getState(): WalletState;
    subscribe(onChange: (state: WalletState) => void): () => void;
    /** Calls back with the accounts that can be used, now and when Reown's settings have arrived. */
    subscribeSocialAccounts(onChange: (accounts: SocialAccount[]) => void): () => void;
    connect(): Promise<void>;
    /** Call it straight from the click: the browser blocks the window otherwise. */
    connectSocialAccount(account: SocialAccount): Promise<void>;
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
        // The settings at dashboard.reown.com win over these when Reown answers, so that is where
        // Google and GitHub are switched on or off.
        features: { analytics: false, email: false, socials: SOCIAL_ACCOUNTS, swaps: false, onramp: false },
        // A plain key pair. Reown's own default, a smart account, signs in a way that our server
        // can't check, and not the same way every time (walletCrypto needs that).
        defaultAccountTypes: { eip155: "eoa" },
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

        subscribeSocialAccounts(onChange) {
            const report = () => {
                const enabled = modal.getRemoteFeatures()?.socials;
                onChange(SOCIAL_ACCOUNTS.filter((a) => Array.isArray(enabled) && enabled.includes(a)));
            };
            report();
            return modal.subscribeRemoteFeatures(report);
        },

        connect: async () => {
            await (modal as any).open();
        },
        connectSocialAccount: async (account) => {
            // Without it Reown opens a window that never loads anything.
            if (!ConnectorController.getAuthConnector()) throw new Error("Reown's wallet is not ready");
            // The same call that Reown's own wallet buttons make. The window for our sign-in
            // message opens right after it, so it must not close windows.
            await ConnectorControllerUtil.connectSocial({ social: account, closeModalOnConnect: false });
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