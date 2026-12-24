import { useState } from "react";
import type { ReactNode, CSSProperties } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useAuth } from "../../auth/AuthProvider";
import {
    useBalance, useDepositInfo, runwayDays, formatRunway, LOW_RUNWAY_DAYS,
} from "./useBalance";
import {
    withdrawEarnings, readOnChain, addUsdcToWallet, withdrawableDeposit, readPlatformFees, withdrawPlatformFees,
} from "./paymentClient";
import { useMyNodeEarnings } from "../nodes/useNodes";
import { DepositModal } from "./DepositModal";
import { WithdrawModal } from "./WithdrawModal";
import { StatisticsSection } from "./StatisticsSection";

// Phase 6 · Wallet. Balance/runway/usage (read-only, Slice 1) + native on-chain
// deposit & earnings-withdraw (Slice 2, via paymentClient — see its header for
// the safety guards). The wallet is the final confirmation gate.

const card: CSSProperties = {
    padding: "var(--space-4)", border: "1px solid var(--border)",
    borderRadius: "var(--radius)", background: "var(--surface-1)",
    display: "flex", flexDirection: "column", gap: "var(--space-3)",
};
const mono: CSSProperties = { fontFamily: "var(--font-mono)" };
const trunc = (s?: string) => (s ? `${s.slice(0, 6)}…${s.slice(-4)}` : "—");
const dt = (iso?: string) => (iso ? new Date(iso).toLocaleString() : "—");
const rejected = (e: unknown) => {
    const c = (e as { code?: unknown })?.code;
    return c === "ACTION_REJECTED" || c === 4001;
};

function Section({ title, children }: { title: string; children: ReactNode }) {
    return (
        <section style={card}>
            <strong style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>{title}</strong>
            {children}
        </section>
    );
}
function Stat({ label, value, tone }: { label: string; value: string; tone?: string }) {
    return (
        <div style={{ display: "flex", flexDirection: "column", gap: 2 }}>
            <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>{label}</span>
            <span style={{ color: tone ?? "var(--text-primary)", fontSize: "var(--text-md)" }}>{value}</span>
        </div>
    );
}

export function WalletPage() {
    const { api, wallet, getSigner } = useAuth();
    const qc = useQueryClient();
    const { data: bal, isLoading, isError } = useBalance(api);
    const { data: info } = useDepositInfo(api);
    const connected = wallet.kind === "connected";

    // On-chain reads: pending payout (withdrawable earnings) — needs wallet + config.
    const { data: onchain } = useQuery({
        queryKey: ["onchain-balances", info?.escrowContractAddress, wallet.kind === "connected" ? wallet.address : null],
        queryFn: async () => readOnChain(await getSigner(), info!),
        enabled: !!info && connected,
        staleTime: 20_000,
    });

    // Null for everyone but the escrow's owner.
    const { data: platformFees } = useQuery({
        queryKey: ["onchain-balances", "platform-fees", info?.escrowContractAddress, wallet.kind === "connected" ? wallet.address : null],
        queryFn: async () => readPlatformFees(await getSigner(), info!),
        enabled: !!info && connected,
        staleTime: 20_000,
    });

    const [depositOpen, setDepositOpen] = useState(false);
    const [withdrawOpen, setWithdrawOpen] = useState(false);
    const [busy, setBusy] = useState(false);
    const [progress, setProgress] = useState<string | null>(null);
    const [err, setErr] = useState<string | null>(null);

    const sym = bal?.tokenSymbol ?? "USDC";
    const money = (n?: number) => `${(n ?? 0).toFixed(2)} ${sym}`;
    const days = runwayDays(bal?.balance, bal?.hourlyBurnRate);
    const lowRunway = days != null && days < LOW_RUNWAY_DAYS;
    const explorerTx = (hash: string) => (info?.explorerUrl ? `${info.explorerUrl}/tx/${hash}` : undefined);
    const pendingPayout = onchain?.pendingPayout ?? 0;
    const maxWithdraw = onchain && bal ? withdrawableDeposit(onchain.userBalance, bal.balance) : 0;
    // Accruing node revenue not yet settled on-chain — will move to the escrow
    // (withdrawable) at the next settlement. Node share only; per-node reliable.
    const { data: nodeEarnings } = useMyNodeEarnings(api);
    const unsettledEarnings = Object.values(nodeEarnings ?? {}).reduce((a, e) => a + (e.pending ?? 0), 0);

    function refresh() {
        qc.invalidateQueries({ queryKey: ["balance"] });
        qc.invalidateQueries({ queryKey: ["onchain-balances"] });
    }

    async function onWithdrawEarnings() {
        if (!info) return;
        if (!window.confirm(`Withdraw your ${money(pendingPayout)} in earnings to your wallet?`)) return;
        setBusy(true); setErr(null); setProgress(null);
        try {
            await withdrawEarnings(await getSigner(), info, (p) => setProgress(p.message));
            setProgress(null);
            refresh();
        } catch (e) {
            setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Withdrawal failed.");
        } finally {
            setBusy(false);
        }
    }

    async function onWithdrawPlatformFees() {
        if (!info || !platformFees) return;
        if (!window.confirm(`Withdraw ${money(platformFees)} in platform fees to your wallet?`)) return;
        setBusy(true); setErr(null); setProgress(null);
        try {
            await withdrawPlatformFees(await getSigner(), info, (p) => setProgress(p.message));
            setProgress("Platform fees sent to your wallet.");
            refresh();
        } catch (e) {
            setProgress(null);
            setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Withdrawal failed.");
        } finally {
            setBusy(false);
        }
    }

    async function onAddUsdc() {
        if (!info) return;
        setBusy(true); setErr(null); setProgress(null);
        try {
            const added = await addUsdcToWallet(await getSigner(), info, sym);
            setProgress(added ? "USDC added to your wallet." : "The token may already be in your wallet.");
        } catch (e) {
            setErr(rejected(e) ? "Cancelled in wallet." : (e as Error).message || "Couldn't add the token.");
        } finally {
            setBusy(false);
        }
    }

    return (
        <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 760 }}>
            <div>
                <h1 style={{ margin: 0 }}>Wallet</h1>
                <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>
                    Your deposit balance funds running VMs. Top up before your runway runs out.
                </p>
            </div>

            {isLoading && <p style={{ color: "var(--text-secondary)" }}>Loading…</p>}
            {isError && <p style={{ color: "var(--danger)" }}>Couldn't load your balance.</p>}
            {err && <p style={{ color: "var(--danger)" }}>{err}</p>}
            {progress && !depositOpen && <p style={{ color: "var(--text-accent)" }}>{progress}</p>}

            {bal && (
                <>
                    <section style={card}>
                        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "flex-start", gap: "var(--space-3)", flexWrap: "wrap" }}>
                            <div>
                                <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Available balance</span>
                                <div style={{ display: "flex", alignItems: "baseline", gap: 8 }}>
                                    <span style={{ fontSize: "var(--text-xl)", fontFamily: "var(--font-display)", fontWeight: 600 }}>{(bal.balance ?? 0).toFixed(2)}</span>
                                    <span style={{ color: "var(--text-secondary)" }}>{sym}</span>
                                </div>
                                <div style={{ marginTop: 4, fontSize: "var(--text-sm)", color: lowRunway ? "var(--warning)" : "var(--text-secondary)" }}>
                                    {days == null ? "No active spend" : `Runway: ${formatRunway(days)}`}
                                    {bal.hourlyBurnRate > 0 ? ` · ${bal.hourlyBurnRate.toFixed(4)} ${sym}/hr` : ""}
                                </div>
                            </div>
                            <div style={{ display: "flex", gap: 8, whiteSpace: "nowrap", flexWrap: "wrap" }}>
                                <button className="btn-primary" disabled={!connected || !info || busy} onClick={() => { setErr(null); setDepositOpen(true); }}>Deposit</button>
                                {connected && <button className="btn-ghost" disabled={!info || busy || maxWithdraw <= 0} onClick={() => { setErr(null); setProgress(null); setWithdrawOpen(true); }}>Withdraw</button>}
                                {connected && <button className="btn-ghost" disabled={!info || busy} onClick={onAddUsdc}>Add USDC to wallet</button>}
                            </div>
                        </div>

                        <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(120px, 1fr))", gap: "var(--space-3)", borderTop: "1px solid var(--border-subtle)", paddingTop: "var(--space-3)" }}>
                            <Stat label="Confirmed" value={money(bal.confirmedBalance)} />
                            <Stat label="Pending deposits" value={money(bal.pendingDeposits)} />
                            <Stat label="Unpaid usage" value={money(bal.unpaidUsage)} tone={bal.unpaidUsage > 0 ? "var(--warning)" : undefined} />
                            <Stat label="Total" value={money(bal.totalBalance)} />
                        </div>

                        {!connected && <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Connect your wallet to deposit or withdraw.</p>}
                    </section>

                    {connected && (
                        <Section title="Earnings">
                            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: "var(--space-3)", flexWrap: "wrap" }}>
                                <div style={{ display: "flex", gap: "var(--space-5)", flexWrap: "wrap" }}>
                                    <div>
                                        <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Withdrawable payout</span>
                                        <div style={{ fontSize: "var(--text-md)" }}>{money(pendingPayout)}</div>
                                    </div>
                                    <div>
                                        <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Unsettled (accruing)</span>
                                        <div style={{ fontSize: "var(--text-md)", color: "var(--text-secondary)" }}>{money(unsettledEarnings)}</div>
                                    </div>
                                </div>
                                <button className="btn-ghost" disabled={busy || pendingPayout <= 0} onClick={onWithdrawEarnings}>Withdraw earnings</button>
                            </div>
                            <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)", lineHeight: 1.5 }}>
                                <strong style={{ fontWeight: "var(--fw-medium)", color: "var(--text-secondary)" }}>Withdrawable</strong> is settled node &amp; template revenue held in the escrow — withdraws the full balance.{" "}
                                <strong style={{ fontWeight: "var(--fw-medium)", color: "var(--text-secondary)" }}>Unsettled</strong> is your nodes&rsquo; share of recent usage, moved to withdrawable after the next on-chain settlement.
                            </p>
                        </Section>
                    )}

                    {platformFees != null && (
                        <Section title="Platform fees">
                            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: "var(--space-3)", flexWrap: "wrap" }}>
                                <Stat label="Held in the escrow" value={money(platformFees)} />
                                <button className="btn-ghost" disabled={busy || platformFees <= 0} onClick={onWithdrawPlatformFees}>Withdraw platform fees</button>
                            </div>
                            <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Shown because this wallet owns the escrow contract.</p>
                        </Section>
                    )}

                    <StatisticsSection api={api} symbol={sym} explorerTx={explorerTx} />

                    {bal.pendingDepositsList && bal.pendingDepositsList.length > 0 && (
                        <Section title="Pending deposits">
                            <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
                                {bal.pendingDepositsList.map((d, i) => (
                                    <div key={i} style={{ display: "flex", justifyContent: "space-between", gap: "var(--space-3)", fontSize: "var(--text-sm)", flexWrap: "wrap" }}>
                                        <span style={{ ...mono, color: "var(--text-secondary)" }}>
                                            {explorerTx(d.txHash) ? <a href={explorerTx(d.txHash)} target="_blank" rel="noreferrer" style={{ color: "var(--accent)" }}>{trunc(d.txHash)}</a> : trunc(d.txHash)}
                                        </span>
                                        <span style={{ color: "var(--text-secondary)" }}>{money(d.amount)}</span>
                                        <span style={{ color: "var(--text-tertiary)" }}>{d.confirmations}/{d.requiredConfirmations} confirmations</span>
                                    </div>
                                ))}
                            </div>
                        </Section>
                    )}

                    {bal.recentUsage && bal.recentUsage.length > 0 && (
                        <Section title="Recent usage">
                            <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
                                {bal.recentUsage.map((u, i) => (
                                    <div key={i} style={{ display: "flex", justifyContent: "space-between", gap: "var(--space-3)", fontSize: "var(--text-sm)", flexWrap: "wrap" }}>
                                        <span style={{ ...mono, color: "var(--text-secondary)" }}>{trunc(u.vmId)}</span>
                                        <span style={{ color: "var(--text-tertiary)" }}>{u.duration.replace(/\.\d+$/, "")}</span>
                                        <span style={{ color: "var(--text-secondary)" }}>{(u.cost ?? 0).toFixed(4)} {sym}</span>
                                        <span style={{ color: "var(--text-tertiary)" }}>{dt(u.createdAt)}</span>
                                    </div>
                                ))}
                            </div>
                        </Section>
                    )}
                </>
            )}

            {info && (
                <Section title="Deposit details">
                    <div style={{ display: "flex", flexDirection: "column", gap: 6, fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>
                        <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                            <span style={{ color: "var(--text-tertiary)", minWidth: 130 }}>Escrow address</span>
                            <span style={{ ...mono, wordBreak: "break-all" }}>
                                {info.explorerUrl ? <a href={`${info.explorerUrl}/address/${info.escrowContractAddress}`} target="_blank" rel="noreferrer" style={{ color: "var(--accent)" }}>{info.escrowContractAddress}</a> : info.escrowContractAddress}
                            </span>
                        </div>
                        <div style={{ display: "flex", gap: 8 }}><span style={{ color: "var(--text-tertiary)", minWidth: 130 }}>Network</span><span>{info.chainName}</span></div>
                        <div style={{ display: "flex", gap: 8 }}><span style={{ color: "var(--text-tertiary)", minWidth: 130 }}>Minimum deposit</span><span>{money(info.minDeposit)}</span></div>
                        <div style={{ display: "flex", gap: 8 }}><span style={{ color: "var(--text-tertiary)", minWidth: 130 }}>Confirmations</span><span>{info.requiredConfirmations}</span></div>
                    </div>
                </Section>
            )}

            {depositOpen && <DepositModal onClose={() => setDepositOpen(false)} />}
            {withdrawOpen && (
                <WithdrawModal max={maxWithdraw} unpaid={bal?.unpaidUsage ?? 0} running={(bal?.hourlyBurnRate ?? 0) > 0} sym={sym} onClose={() => setWithdrawOpen(false)} />
            )}
        </div>
    );
}