// ============================================
// IMPORTS - Reuse packages from main app
// ============================================
import { createAppKit } from '@reown/appkit';
import { EthersAdapter } from '@reown/appkit-adapter-ethers';
import { mainnet, polygon, polygonAmoy, arbitrum, sepolia } from '@reown/appkit/networks';
import { BrowserProvider } from 'ethers';
import { readDeclaration, sameWallet } from './nodeDeclaration.js';

// ============================================
// CONFIGURATION
// ============================================

const WALLETCONNECT_PROJECT_ID = import.meta.env.VITE_WALLETCONNECT_PROJECT_ID || '708cede4d366aa77aead71dbc67d8ae5';

const metadata = {
    name: 'DeCloud Node Authorization',
    description: 'Authorize your compute node with wallet signature',
    url: window.location.origin,
    icons: [`${window.location.origin}/favicon.ico`]
};

// ============================================
// STATE
// ============================================

let appKitModal = null;
let ethersProvider = null;
let ethersSigner = null;
let connectedAddress = null;
let appKitUnsubscribers = [];

const CONNECT_LABEL = 'Connect Wallet & Sign';
const CHANGE_LABEL = 'Change wallet';

// The node declaration from the link; null when the link holds anything else.
const declaration = readDeclaration(window.location.search);

// ============================================
// INITIALIZATION
// ============================================

document.addEventListener('DOMContentLoaded', async () => {
    // Earlier versions of this page kept the last signature in the browser.
    localStorage.removeItem('lastSignature');
    localStorage.removeItem('lastSignatureTime');

    // SECURITY: anyone can make a link to this page. Without a node declaration
    // there is nothing to sign, so no wallet is connected either.
    if (!declaration) {
        document.getElementById('content').style.display = 'none';
        showError('This link does not hold a node registration, so there is nothing to sign here. ' +
            'Run "decloud register" on your node and open the link it shows.');
        return;
    }

    document.getElementById('machineId').textContent = declaration.machineId;
    document.getElementById('expectedWallet').textContent = declaration.wallet;
    document.getElementById('location').textContent = `${declaration.country}, ${declaration.region}`;
    document.getElementById('messageText').textContent = declaration.message;

    // Setup event listeners
    document.getElementById('connectButton').addEventListener('click', connectWallet);
    document.getElementById('signButton').addEventListener('click', signMessage);
    document.getElementById('copyButton').addEventListener('click', copySignature);

    // Initialize AppKit for better UX
    console.log('[Sign] Initializing AppKit...');
    await initializeAppKit();
});

// ============================================
// APPKIT INITIALIZATION
// ============================================

/**
 * Initialize Reown AppKit with WalletConnect support
 * SECURITY: Provides secure wallet connection with mobile support
 */
async function initializeAppKit() {
    if (appKitModal) {
        return appKitModal;
    }

    try {
        updateLoadingProgress(50);

        // Create AppKit instance - supports both mobile and desktop
        appKitModal = createAppKit({
            adapters: [new EthersAdapter()],
            networks: [polygonAmoy, polygon, mainnet, arbitrum, sepolia],
            projectId: WALLETCONNECT_PROJECT_ID,
            metadata: metadata,
            features: {
                analytics: false,
                email: false,
                socials: [],
                swaps: false,
                onramp: false
            },
            themeMode: document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light',
            themeVariables: {
                '--w3m-accent': getComputedStyle(document.documentElement).getPropertyValue('--accent').trim(),
                '--w3m-border-radius-master': '10px'
            }
        });

        updateLoadingProgress(100);
        console.log('[Sign] AppKit initialized successfully');

        // Set up event listeners
        setupAppKitListeners();

        return appKitModal;

    } catch (error) {
        console.error('[Sign] AppKit initialization error:', error);
        updateLoadingProgress(0);

        // If AppKit fails, we can still use browser wallet as fallback
        console.log('[Sign] AppKit failed, browser wallet will be used as fallback');
    }
}

// ============================================
// APPKIT EVENT LISTENERS
// ============================================

function setupAppKitListeners() {
    if (!appKitModal) return;

    // Clean up previous listeners
    if (appKitUnsubscribers.length > 0) {
        appKitUnsubscribers.forEach(unsub => unsub());
        appKitUnsubscribers = [];
    }

    // Subscribe to account changes
    const unsubscribeAccount = appKitModal.subscribeAccount(async (account) => {
        console.log('[Sign] Account state:', account);

        if (account.isConnected && account.address) {
            // User just connected
            if (connectedAddress !== account.address) {
                connectedAddress = account.address;

                try {
                    // Get provider and signer
                    const walletProvider = appKitModal.getWalletProvider();
                    if (!walletProvider) {
                        throw new Error('Wallet provider not available');
                    }

                    ethersProvider = new BrowserProvider(walletProvider);
                    ethersSigner = await ethersProvider.getSigner();

                    console.log('[Sign] Provider and signer ready');

                    // Close modal and show connected state
                    appKitModal.close();
                    showWalletConnected(account.address);

                } catch (error) {
                    console.error('[Sign] Provider error:', error);
                    showError('Failed to setup wallet provider: ' + error.message);
                }
            }
        } else if (!account.isConnected && connectedAddress) {
            // User disconnected
            console.log('[Sign] User disconnected');
            location.reload();
        }
    });

    // Store unsubscribe function
    appKitUnsubscribers = [unsubscribeAccount];
}

// ============================================
// WALLET CONNECTION
// ============================================

/**
 * Connect wallet using AppKit (supports WalletConnect, MetaMask, etc.)
 * SECURITY: Uses industry-standard wallet connection patterns
 */
async function connectWallet() {
    const btn = document.getElementById('connectButton');

    try {
        btn.disabled = true;
        btn.innerHTML = '<div class="spinner"></div> Loading...';
        showLoading(true);
        hideError();

        // Try to open AppKit modal first
        if (appKitModal) {
            console.log('[Sign] Opening AppKit modal...');
            await appKitModal.open();

            // Check if user closed modal without connecting
            setTimeout(() => {
                const currentAddress = appKitModal.getAddress();
                if (!sameWallet(currentAddress, declaration.wallet)) {
                    resetConnectButton(btn);
                    showLoading(false);
                }
            }, 1000);

        } else {
            // Fallback: Use browser wallet directly (MetaMask, etc.)
            console.log('[Sign] Using browser wallet as fallback...');
            await connectBrowserWallet();
        }

    } catch (error) {
        console.error('[Sign] Connection error:', error);
        showError('Failed to connect wallet: ' + error.message);
        resetConnectButton(btn);
        showLoading(false);
    }
}

/**
 * Fallback: Connect using browser wallet (MetaMask, etc.)
 * SECURITY: Direct connection for desktop browsers
 */
async function connectBrowserWallet() {
    if (typeof window.ethereum === 'undefined') {
        throw new Error('No wallet detected. Please install MetaMask or use WalletConnect on mobile.');
    }

    // Request account access
    const accounts = await window.ethereum.request({
        method: 'eth_requestAccounts'
    });

    if (accounts.length === 0) {
        throw new Error('No accounts found');
    }

    ethersProvider = new BrowserProvider(window.ethereum);
    ethersSigner = await ethersProvider.getSigner();
    connectedAddress = await ethersSigner.getAddress();

    showWalletConnected(connectedAddress);
}

// ============================================
// SIGNATURE FLOW
// ============================================

/**
 * Sign the message with connected wallet
 * SECURITY: Message signature proves wallet ownership
 */
async function signMessage() {
    try {
        if (!ethersSigner) {
            throw new Error('Wallet not connected');
        }

        // SECURITY: ask the wallet itself, it may have changed since it connected
        if (!sameWallet(await ethersSigner.getAddress(), declaration.wallet)) {
            throw new Error('this is not the wallet the node is registered for');
        }

        showLoading(true);
        hideError();

        // SECURITY: Sign the message
        const signature = await ethersSigner.signMessage(declaration.message);

        // SECURITY: Validate signature format
        if (!signature || !signature.match(/^0x[a-fA-F0-9]{130}$/)) {
            throw new Error('Invalid signature format');
        }

        // Display result
        document.getElementById('signatureText').textContent = signature;
        document.getElementById('signatureResult').style.display = 'block';
        document.getElementById('walletConnected').style.display = 'none';
        showLoading(false);

        console.log('[Sign] Signature generated successfully');

    } catch (error) {
        console.error('[Sign] Signing error:', error);

        let errorMessage = 'Failed to sign message: ' + error.message;

        // Handle user rejection
        if (error.code === 'ACTION_REJECTED' || error.code === 4001) {
            errorMessage = 'Signature request rejected by user';
        } else if (error.message?.includes('User rejected')) {
            errorMessage = 'Signature request rejected by user';
        }

        showError(errorMessage);
        showLoading(false);
    }
}

/**
 * Copy signature to clipboard
 */
function copySignature() {
    const signature = document.getElementById('signatureText').textContent;

    navigator.clipboard.writeText(signature).then(() => {
        const btn = document.getElementById('copyButton');
        const originalText = btn.textContent;
        btn.textContent = 'Copied';

        setTimeout(() => {
            btn.textContent = originalText;
        }, 2000);
    }).catch(err => {
        showError('Failed to copy: ' + err.message);
    });
}

// ============================================
// UI HELPER FUNCTIONS
// ============================================

function showWalletConnected(address) {
    const matches = sameWallet(address, declaration.wallet);
    const connectButton = document.getElementById('connectButton');

    document.getElementById('connectedWallet').textContent = address;
    document.getElementById('walletConnected').style.display = 'block';
    document.getElementById('signButton').style.display = matches ? '' : 'none';
    document.getElementById('walletSelection').style.display = matches ? 'none' : 'block';
    connectButton.disabled = false;
    connectButton.textContent = matches ? CONNECT_LABEL : CHANGE_LABEL;
    showLoading(false);

    if (matches) {
        hideError();
    } else {
        showError(`This is not the wallet the node is registered for. Switch to ${declaration.wallet} to sign.`);
    }
}

function showLoading(show) {
    document.getElementById('loading').style.display = show ? 'block' : 'none';
}

function showError(msg) {
    document.getElementById('error').textContent = msg;
    document.getElementById('error').style.display = 'block';
    showLoading(false);
}

function hideError() {
    document.getElementById('error').style.display = 'none';
}

function resetConnectButton(btn) {
    btn.disabled = false;
    btn.textContent = connectedAddress ? CHANGE_LABEL : CONNECT_LABEL;
}

function updateLoadingProgress(percent) {
    const bar = document.getElementById('sdk-loading-bar');
    const progress = document.getElementById('sdk-loading-progress');

    if (percent > 0 && percent < 100) {
        bar.classList.add('active');
    } else {
        bar.classList.remove('active');
    }

    progress.style.width = `${percent}%`;
}

// ============================================
// ACCOUNT CHANGE LISTENERS
// ============================================

// Listen for account changes in browser wallet
if (typeof window.ethereum !== 'undefined') {
    window.ethereum.on('accountsChanged', (accounts) => {
        if (accounts.length === 0) {
            // Disconnected
            location.reload();
        } else {
            // Account changed
            location.reload();
        }
    });
}

console.log('[Sign] Initialization complete');