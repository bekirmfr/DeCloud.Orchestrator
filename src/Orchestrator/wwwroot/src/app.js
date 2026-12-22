// ============================================
// IMPORTS - ES6 Modules
// ============================================
import { createAppKit } from '@reown/appkit';
import { EthersAdapter } from '@reown/appkit-adapter-ethers';
import { mainnet, polygon, polygonAmoy, arbitrum } from '@reown/appkit/networks';
import { BrowserProvider } from 'ethers';
import { createDecloudSiweConfig } from './siwe-config.js';

import {
    initializePayment,
    getBalance,
    showBalanceModal,
    isInitialized as isPaymentInitialized
} from './payment.js';
// Shared utilities + extracted modules
import {
    showToast,
    makeModalAccessible
} from './utils.js';
import { ensureTosAccepted } from './tos.js';

// ============================================
// CONFIGURATION
// ============================================

// SECURITY: Load from environment or use default
const WALLETCONNECT_PROJECT_ID = import.meta.env.VITE_WALLETCONNECT_PROJECT_ID || '708cede4d366aa77aead71dbc67d8ae5';

const CONFIG = {
    orchestratorUrl: localStorage.getItem('orchestratorUrl') || window.location.origin,
    wallet: null,
    metadata: {
        name: 'DeCloud Platform',
        description: 'Decentralized Cloud Computing Platform',
        url: window.location.origin,
        icons: [`${window.location.origin}/favicon.ico`]
    }
};

// ============================================
// STATE
// ============================================
let authToken = null;
let refreshToken = null;
let currentUser = null;
let tokenRefreshTimer = null;

// Wallet connection state
let ethersProvider = null;
let ethersSigner = null;
let connectedAddress = null;
let appKitModal = null;

// Shared in-flight refresh promise (single-flight) + access-token exp decoder.
let refreshInFlight = null;
function decodeJwtExpMs(token) {
    try {
        const b64 = token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
        const payload = JSON.parse(atob(b64));
        return payload?.exp ? payload.exp * 1000 : 0;
    } catch { return 0; }
}

// AppKit unsubscribe functions
let appKitUnsubscribers = [];

// ============================================
// INITIALIZATION
// ============================================
document.addEventListener('DOMContentLoaded', async () => {
    console.log('[App] Initializing DeCloud v' + __APP_VERSION__);


    const sessionRestored = await restoreSession();
    if (!sessionRestored) {
        showLogin();
    } else {
        // /?page=settings is the one page left here. Any other name (an old
        // bookmark of a page that moved) goes to the new app.
        const requestedPage = new URLSearchParams(location.search).get('page');
        if (requestedPage) {
            if (document.getElementById(`page-${requestedPage}`)) {
                showPage(requestedPage);
            } else {
                // Unknown or RETIRED page. There is no longer a default
                // `.page active` to fall back to — page-dashboard carried it and
                // has been migrated to /app — so doing nothing would leave a
                // blank shell. Stale links (e.g. /?page=virtual-machines) go home.
                location.replace('/app');
            }
        }
    }

});


// ============================================
// APPKIT INITIALIZATION
// ============================================

/**
 * Initialize Reown AppKit with modern createAppKit approach
 */
async function initializeAppKit() {
    if (appKitModal) {
        return appKitModal;
    }

    try {
        console.log('[AppKit] Initializing...');
        updateLoadingProgress(50);

        // SIWE One-Click Auth, wired to the /api/auth endpoints.
        const siweConfig = createDecloudSiweConfig({
            orchestratorUrl: CONFIG.orchestratorUrl,
            getChainId: () => {
                try { return Number(appKitModal?.getChainId?.()) || 137; } catch { return 137; }
            },
            onAuthenticated: (accessToken, user) => {
                authToken = accessToken;
                currentUser = user;
                localStorage.setItem('authToken', accessToken);
                CONFIG.wallet = user?.walletAddress || connectedAddress;
                if (CONFIG.wallet) localStorage.setItem('wallet', CONFIG.wallet);
                if (appKitModal) appKitModal.close();
                showDashboard();
                setupTokenRefresh();
                refreshData();
                gateTosAfterEntry();
                if (ethersSigner) {
                    initializePayment(ethersSigner)
                        .catch(e => console.warn('[Payment] init failed:', e?.message));
                }
            },
            onSignOut: () => { clearSession(); showLogin(); }
        });

        // Create AppKit instance with unified configuration
        appKitModal = createAppKit({
            adapters: [new EthersAdapter()],
            networks: [polygonAmoy, polygon, mainnet, arbitrum],
            projectId: WALLETCONNECT_PROJECT_ID,
            metadata: CONFIG.metadata,
            siweConfig,
            features: {
                analytics: true,
                email: false,
                socials: [],
                swaps: false,
                onramp: false
            },
            themeMode: 'dark',
            themeVariables: {
                '--w3m-accent': '#10b981',
                '--w3m-border-radius-master': '8px'
            }
        });

        updateLoadingProgress(100);
        console.log('[AppKit] Initialized successfully');

        // Set up event listeners
        setupAppKitListeners();

        return appKitModal;

    } catch (error) {
        console.error('[AppKit] Initialization error:', error);
        updateLoadingProgress(0);
        throw new Error('Failed to initialize wallet connection. Please refresh and try again.');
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
        console.log('[AppKit] Account state:', account);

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

                    console.log('[AppKit] Provider and signer ready');

                    // Session-restore path: SIWE getSession restores the session
                    // WITHOUT firing onAuthenticated, so payment init must happen
                    // here. Also covers wallet account switches.
                    //
                    // authToken is read as "sign-in has completed", not as
                    // something payment needs — initializePayment takes no token,
                    // and deposit-info is anonymous. On fresh login it is still
                    // null at this point, so this branch skips and onAuthenticated
                    // is the sole initializer for that path. Without it both would
                    // run, since onAuthenticated does not check
                    // isPaymentInitialized() before calling.
                    if (authToken && !isPaymentInitialized()) {
                        initializePayment(ethersSigner)
                            .catch(e => console.warn('[Payment] init failed:', e?.message));
                    }

                    // Authentication is driven by AppKit's SIWE flow
                    // (verifyMessage -> onAuthenticated). Do NOT trigger it here.
                } catch (error) {
                    console.error('[AppKit] Provider error:', error);
                    handleConnectionError(error);
                }
            }
        } else if (!account.isConnected && connectedAddress) {
            // User disconnected
            console.log('[AppKit] User disconnected');
            disconnect();
        }
    });

    // Subscribe to network changes
    const unsubscribeNetwork = appKitModal.subscribeNetwork((network) => {
        console.log('[AppKit] Network changed:', network);
    });

    // Store unsubscribe functions
    appKitUnsubscribers = [unsubscribeAccount, unsubscribeNetwork];
}

// ============================================
// WALLET CONNECTION
// ============================================

async function connectWallet() {
    const btn = document.getElementById('connect-wallet-btn');

    try {
        btn.disabled = true;
        btn.innerHTML = '<div class="spinner"></div> Loading...';
        showLoginStatus('info', 'Initializing wallet connection...');

        // Initialize AppKit if not already done
        if (!appKitModal) {
            await initializeAppKit();
        }

        // Open AppKit modal - handles everything automatically
        console.log('[Connection] Opening AppKit modal...');
        await appKitModal.open();

        // Reset button after modal opens (it may be closed without connecting)
        setTimeout(() => {
            const currentAddress = appKitModal.getAddress();
            if (!currentAddress) {
                resetConnectButton(btn);
                hideLoginStatus();
            }
        }, 1000);

    } catch (error) {
        console.error('[Connection] Error:', error);
        handleConnectionError(error);
        resetConnectButton(btn);
    }
}

// ============================================
// DISCONNECT
// ============================================

async function disconnect() {
    console.log('[Disconnect] Disconnecting wallet...');

    // Disconnect AppKit
    if (appKitModal) {
        try {
            await appKitModal.disconnect();
        } catch (e) {
            console.log('[AppKit] Disconnect error:', e);
        }
    }

    // Cleanup listeners
    if (appKitUnsubscribers.length > 0) {
        appKitUnsubscribers.forEach(unsub => {
            try {
                unsub();
            } catch (e) {
                console.log('[AppKit] Unsubscribe error:', e);
            }
        });
        appKitUnsubscribers = [];
    }

    // Reset state
    ethersProvider = null;
    ethersSigner = null;
    connectedAddress = null;

    clearSession();
    showLogin();
    showToast('Disconnected', 'info');
}

function clearSession() {
    authToken = null;
    refreshToken = null;
    currentUser = null;
    CONFIG.wallet = null;

    // SECURITY: Clear sensitive data
    localStorage.removeItem('authToken');
    localStorage.removeItem('wallet');
    localStorage.removeItem('connectionType');

    if (tokenRefreshTimer) {
        clearInterval(tokenRefreshTimer);
        tokenRefreshTimer = null;
    }

    // Update UI
    const walletDisplay = document.getElementById('wallet-display');
    const walletBadge = document.getElementById('wallet-badge');
    const disconnectBtn = document.getElementById('disconnect-btn');

    if (walletDisplay) walletDisplay.textContent = 'Not connected';
    if (walletBadge) walletBadge.classList.remove('connected');
    if (disconnectBtn) disconnectBtn.style.display = 'none';
}

// ============================================
// SESSION RESTORATION
// ============================================

async function restoreSession() {
    const storedToken = localStorage.getItem('authToken');
    const storedWallet = localStorage.getItem('wallet');

    console.log('[Session] Attempting to restore session...');

    // Fast path: a still-valid access token -> no network, no refresh, no race.
    if (storedToken && storedWallet && decodeJwtExpMs(storedToken) > Date.now() + 30_000) {
        authToken = storedToken;
        CONFIG.wallet = storedWallet;
        initializeAppKit().catch(e => console.log('[AppKit] Background init failed:', e));
        setupTokenRefresh();
        showDashboard();
        refreshData();
        gateTosAfterEntry();
        return true;
    }

    // Expired/absent access token: cookie-based refresh (single-flight).
    if (storedWallet) {
        const refreshed = await refreshAuthToken();
        if (refreshed) {
            CONFIG.wallet = storedWallet;
            initializeAppKit().catch(e => console.log('[AppKit] Background init failed:', e));
            setupTokenRefresh();
            showDashboard();
            refreshData();
            gateTosAfterEntry();
            return true;
        }
    }

    console.log('[Session] No valid session found');
    return false;
}

// ============================================
// TERMS OF SERVICE GATE
// ============================================

// Run the ToS acceptance gate after the user enters the app. Fire-and-forget: the
// dashboard is already rendered; if acceptance is required the gate shows a blocking
// modal over it, and declining disconnects. The server-side CreateVmAsync gate stays
// authoritative regardless of this UX check. Common case (already accepted) is a
// single status request with no signer needed.
function gateTosAfterEntry() {
    // Admins operate the platform rather than consume it as tenants, so don't force
    // the ToS modal on a pure admin session. The server-side CreateVmAsync gate still
    // requires *any* wallet — admin or not — to accept before deploying a tenant VM.
    // Visibility-only exemption; grants no privilege.
    if (tokenHasAdminRole(authToken)) return;
    ensureTosAccepted({ api, getSigner: getReadySigner })
        .then(accepted => { if (!accepted) disconnect(); })
        .catch(e => console.error('[ToS] gate failed:', e));
}

// Return a wallet signer, acquiring it from AppKit if the session was restored
// (no fresh connect) and the signer is not yet in memory. Returns null if the wallet
// is not connected — the ToS modal then surfaces a "connect to sign" error, which can
// only happen when a re-acceptance is required after a restore.
async function getReadySigner() {
    if (ethersSigner) return ethersSigner;
    try {
        await initializeAppKit();
        const provider = appKitModal?.getWalletProvider?.();
        if (provider) {
            ethersProvider = new BrowserProvider(provider);
            ethersSigner = await ethersProvider.getSigner();
            return ethersSigner;
        }
    } catch (e) {
        console.warn('[ToS] signer acquisition failed:', e?.message);
    }
    return null;
}

// ============================================
// ERROR HANDLING & UI HELPERS
// ============================================

function handleConnectionError(error) {
    let errorMsg = 'Connection failed. ';

    if (error.code === 4001 || error.message?.includes('rejected')) {
        errorMsg = 'Connection rejected. Please approve the connection request.';
    } else if (error.message?.includes('cancelled')) {
        errorMsg = 'Connection cancelled.';
    } else if (error.message?.includes('timeout')) {
        errorMsg = 'Connection timeout. Please check your network and try again.';
    } else {
        errorMsg = 'Connection failed. Please try again or contact support.';
    }

    showLoginStatus('error', errorMsg);
    console.error('[Connection] Error details:', error);
}

function resetConnectButton(btn) {
    if (!btn) return;

    btn.disabled = false;
    btn.innerHTML = `
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
            <path d="M21 12V7a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v10a2 2 0 0 0 2 2h7" />
            <path d="M16 12h4a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2h-4a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2z" />
            <circle cx="18" cy="15" r="1" />
        </svg>
        Connect Wallet
    `;
}

function updateLoadingProgress(percent) {
    const bar = document.getElementById('sdk-loading-progress');
    const container = document.getElementById('sdk-loading-bar');

    if (bar && container) {
        if (percent > 0 && percent < 100) {
            container.style.opacity = '1';
            bar.style.width = percent + '%';
        } else {
            setTimeout(() => {
                container.style.opacity = '0';
                setTimeout(() => {
                    bar.style.width = '0%';
                }, 300);
            }, 500);
        }
    }
}

// ============================================
// TOKEN REFRESH
// ============================================

function refreshAuthToken() {
    if (refreshInFlight) return refreshInFlight;
    refreshInFlight = (async () => {
        try {
            const response = await fetch(`${CONFIG.orchestratorUrl}/api/auth/refresh`, {
                method: 'POST',
                credentials: 'include',            // sends the httpOnly refresh cookie
                headers: { 'Content-Type': 'application/json' }
            });

            if (!response.ok) {
                console.error('[Auth] Token refresh failed:', response.status);
                // Only 401/403 is a definitive rejection (the server also clears
                // the cookie on invalid refresh). 5xx/429 is indeterminate — the
                // cookie is still valid, so signal "unknown", not "invalid".
                return response.status === 401 || response.status === 403 ? false : null;
            }

            const data = await response.json();
            if (data.success && data.data?.accessToken) {
                authToken = data.data.accessToken;
                currentUser = data.data.user;
                localStorage.setItem('authToken', authToken);
                console.log('[Auth] Token refreshed successfully');
                return true;
            }
            return false;
        } catch (error) {
            // Thrown fetch = transport failure (aborted, offline, DNS). This is
            // indeterminate, NOT a credential rejection — the httpOnly refresh
            // cookie is still valid. Signal "unknown" so callers keep the session.
            console.error('[Auth] Token refresh error:', error);
            return null;
        } finally {
            refreshInFlight = null;
        }
    })();
    return refreshInFlight;
}

function setupTokenRefresh() {
    if (tokenRefreshTimer) {
        clearInterval(tokenRefreshTimer);
    }

    tokenRefreshTimer = setInterval(async () => {
        console.log('[Auth] Auto-refreshing token...');
        const refreshed = await refreshAuthToken();
        if (refreshed === false) {
            // Server definitively rejected the refresh token.
            console.error('[Auth] Refresh token rejected by server, logging out');
            clearSession();
            showLogin();
        } else if (refreshed === null) {
            // Transport failure or server error — the httpOnly cookie is still
            // valid. Keep the session; the next interval (or the api() 401 path)
            // retries. Do NOT destroy valid credentials on unverifiable evidence.
            console.warn('[Auth] Token refresh unreachable, will retry');
        }
    }, 50 * 60 * 1000);
}

// ============================================
// API HELPER
// ============================================

async function api(endpoint, options = {}) {
    const headers = {
        'Content-Type': 'application/json',
        ...(authToken ? { 'Authorization': `Bearer ${authToken}` } : {}),
        ...options.headers
    };

    const response = await fetch(`${CONFIG.orchestratorUrl}${endpoint}`, {
        ...options,
        credentials: 'include',
        headers
    });

    if (response.status === 401) {
        console.log('[API] 401 received, attempting token refresh...');
        const refreshed = await refreshAuthToken();

        if (refreshed === true) {
            headers['Authorization'] = `Bearer ${authToken}`;
            return fetch(`${CONFIG.orchestratorUrl}${endpoint}`, {
                ...options,
                headers
            });
        }
        if (refreshed === false) {
            // Server definitively rejected the refresh token — real logout.
            disconnect();
            throw new Error('Session expired. Please log in again.');
        }
        // refreshed === null: couldn't reach the refresh endpoint. Don't destroy
        // a session we can't prove is invalid — fail this one request; a later
        // call retries once the network recovers.
        throw new Error('Network error. Please try again.');
    }

    return response;
}

// ============================================
// UI FUNCTIONS
// ============================================

function showLogin() {
    document.getElementById('login-overlay').classList.add('active');
    document.getElementById('login-overlay').style.display = 'flex';
    document.getElementById('app-container').style.display = 'none';
}

function showDashboard() {
    // ── Nav-of-record handoff (frontend migration) ────────────────────────
    // /app is the home now. This is the ONE authenticated entry point — it runs
    // both on session restore and after a fresh sign-in — so redirecting here
    // covers every way a signed-in user arrives.
    //
    // The ?page= guard is load-bearing: /?page=settings is how the balance panel
    // (platform-fee withdrawal, frozen-contract withdrawal) is reached until it
    // moves to /app. Without the guard that address would bounce to /app.
    //
    // replace() not assign(): the bare "/" shouldn't sit in history, or Back
    // from /app lands on a URL that immediately redirects forward again.
    if (!new URLSearchParams(location.search).get('page')) {
        location.replace('/app');
        return;
    }

    document.getElementById('login-overlay').classList.remove('active');
    document.getElementById('login-overlay').style.display = 'none';
    document.getElementById('app-container').style.display = 'flex';

    if (CONFIG.wallet) {
        const shortAddress = `${CONFIG.wallet.slice(0, 6)}...${CONFIG.wallet.slice(-4)}`;
        const walletDisplay = document.getElementById('wallet-display');
        const walletBadge = document.getElementById('wallet-badge');
        const disconnectBtn = document.getElementById('disconnect-btn');
        const settingsWallet = document.getElementById('settings-wallet');

        if (walletDisplay) walletDisplay.textContent = shortAddress;
        if (walletBadge) walletBadge.classList.add('connected');
        if (disconnectBtn) disconnectBtn.style.display = 'block';
        if (settingsWallet) settingsWallet.value = CONFIG.wallet;
    }
    loadUserBalance();
}

// Reads the role from the access token. Only used to skip the entry ToS prompt.
function tokenHasAdminRole(token) {
    if (!token) return false;
    try {
        const payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
        const claim = payload['http://schemas.microsoft.com/ws/2008/06/identity/claims/role']
            ?? payload.role ?? payload.roles;
        if (!claim) return false;
        return Array.isArray(claim) ? claim.includes('Admin') : claim === 'Admin';
    } catch { return false; }
}

function showLoginStatus(type, message) {
    const status = document.getElementById('login-status');
    if (!status) return;

    status.className = `login-status ${type}`;
    status.textContent = message;
    status.style.display = 'block';
}

function hideLoginStatus() {
    const status = document.getElementById('login-status');
    if (status) {
        status.style.display = 'none';
    }
}

// showToast moved to utils.js.

function showPage(pageName) {
    document.querySelectorAll('.page').forEach(page => {
        page.classList.remove('active');
    });

    document.querySelectorAll('.nav-item').forEach(item => {
        item.classList.remove('active');
    });

    const selectedPage = document.getElementById(`page-${pageName}`);
    if (selectedPage) {
        selectedPage.classList.add('active');
    }

    const selectedNav = document.querySelector(`.nav-item[data-page="${pageName}"]`);
    if (selectedNav) {
        selectedNav.classList.add('active');
    }
}

// ============================================
// DATA LOADING FUNCTIONS
// ============================================

// The dashboard and VM-list pages this used to refresh are retired (migrated to
// /app). Only the balance remains.
async function refreshData() {
    await loadUserBalance();
}

// ============================================
// PAYMENT & BALANCE
// ============================================

/**
 * Load and display user balance
 */
async function loadUserBalance() {
    const balanceEl = document.getElementById('user-balance');
    try {
        const balance = await getBalance();
        updateBalanceDisplay(balance);
        balanceEl?.classList.remove('stale');
        balanceEl?.removeAttribute('title');
        return balance;
    } catch (error) {
        console.warn('[Balance] Failed to load:', error.message);
        // Keep the last known figure — blanking it on a momentary RPC blip is
        // worse than showing it — but stop presenting it as current. api() has
        // already disconnected if the session is dead, so reaching here means a
        // transport or chain failure: the number is true, just not fresh.
        if (balanceEl) {
            balanceEl.classList.add('stale');
            balanceEl.title = `Could not refresh: ${error.message}`;
        }
        return null;
    }
}

/**
 * Update balance in UI
 */
function updateBalanceDisplay(balance) {
    const balanceEl = document.getElementById('user-balance');
    const balanceContainer = document.getElementById('balance-container');

    if (balanceEl && balance) {
        balanceEl.textContent = `${balance.balance.toFixed(2)}`;

        // Show low balance warning (less than $5)
        if (balance.balance < 5) {
            balanceEl.classList.add('low-balance');
        } else {
            balanceEl.classList.remove('low-balance');
        }
    }

    if (balanceContainer) {
        balanceContainer.style.display = 'flex';
    }
}

/**
 * Handle balance card click - opens balance detail modal
 */
async function handleBalanceCardClick() {
    console.debug('[Payment] Balance card clicked');
    // After a reload the dashboard is interactive before AppKit's background
    // reconnect completes. getReadySigner() is the existing seam for exactly
    // this state (same as the ToS gate) — it acquires the signer from AppKit
    // on demand. Null only if the wallet is genuinely not connected.
    const signer = await getReadySigner();
    if (!signer) {
        console.warn('[Payment] Please connect your wallet first.');
        showToast('Please connect your wallet first', 'error');
        return;
    }

    if (!isPaymentInitialized()) {
        // The signer may have been acquired just now by getReadySigner(),
        // bypassing the subscribeAccount init. Same trigger, applied at the
        // on-demand seam. No token check: the user is already inside the
        // dashboard, and initializePayment does not need one.
        // Fail closed if init genuinely fails.
        try {
            await initializePayment(signer);
        } catch (e) {
            console.warn('[Payment] init failed:', e?.message);
            showToast('Payment system not available', 'error');
            return;
        }
    }

    showBalanceModal();
}



// ============================================
// MODALS
// ============================================

// Tracks accessibility-cleanup functions per static modal so we can run them
// when the modal is closed (regardless of how it was closed).
const _modalA11yCleanups = new Map();

function openStaticModal(modalEl, options = {}) {
    if (!modalEl) return;
    modalEl.classList.add('active');
    if (_modalA11yCleanups.has(modalEl)) _modalA11yCleanups.get(modalEl)();
    const cleanup = makeModalAccessible(modalEl, () => closeModal(modalEl.id), options);
    _modalA11yCleanups.set(modalEl, cleanup);
}

function closeModal(modalId) {
    const modalEl = document.getElementById(modalId);
    if (!modalEl) return;
    closeStaticModal(modalEl);
}

function closeStaticModal(modalEl) {
    if (!modalEl) return;
    modalEl.classList.remove('active');
    const cleanup = _modalA11yCleanups.get(modalEl);
    if (cleanup) {
        cleanup();
        _modalA11yCleanups.delete(modalEl);
    }
}

window.openStaticModal = openStaticModal;
window.closeStaticModal = closeStaticModal;

// ============================================
// SETTINGS
// ============================================

function saveSettings() {
    const orchestratorUrl = document.getElementById('settings-orchestrator-url').value.trim();

    if (orchestratorUrl && orchestratorUrl !== CONFIG.orchestratorUrl) {
        CONFIG.orchestratorUrl = orchestratorUrl;
        localStorage.setItem('orchestratorUrl', orchestratorUrl);
        showToast('Settings saved. Please reconnect your wallet.', 'success');
        setTimeout(() => disconnect(), 2000);
    } else {
        showToast('No changes to save', 'info');
    }
}

document.addEventListener('DOMContentLoaded', () => {
    const settingsUrl = document.getElementById('settings-orchestrator-url');
    if (settingsUrl) {
        settingsUrl.value = CONFIG.orchestratorUrl;
    }
});

// ============================================
// EXPOSE FUNCTIONS TO WINDOW (for onclick handlers)
// ============================================
window.api = api;
window.connectWallet = connectWallet;
window.disconnect = disconnect;
window.showPage = showPage;
window.saveSettings = saveSettings;
window.ethersSigner = () => ethersSigner;
window.handleBalanceCardClick = handleBalanceCardClick;
