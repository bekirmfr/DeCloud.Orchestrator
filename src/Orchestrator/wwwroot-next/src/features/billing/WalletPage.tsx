import { useState } from "react";
import type { ReactNode, CSSProperties } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { credits, useBalance, useDepositInfo, runwayDays, formatRunway, LOW_RUNWAY_DAYS, rate } from "./useBalance";
import { EarningsSection } from "./EarningsSection";
import { DepositModal } from "./DepositModal";
import { PaymentDetails } from "./PaymentDetails";
import { StatisticsSection } from "./StatisticsSection";

// Phase 6 · Wallet. Balance/runway/usage (read-only, Slice 1) + native on-chain
// credit purchase & earnings withdrawal (via paymentClient — see its header for
// the safety guards). The wallet is the final confirmation gate.

const card: CSSProperties = {
    padding: "var(--space-4)", border: "1px solid var(--border)",
    borderRadius: "var(--radius)", background: "var(--surface-1)",
    display: "flex", flexDirection: "column", gap: "var(--space-3)",
};
const mono: CSSProperties = { fontFamily: "var(--font-mono)" };
const trunc = (s?: string) => (s ? `${s.slice(0, 6)}…${s.slice(-4)}` : "—");
const dt = (iso?: string) => (iso ? new Date(iso).toLocaleString() : "—");

function Section({ title, children }: { title: string; children: ReactNode }) {
    return (
        <section style={card}>
            <strong style={{ fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>{title}</strong>
            {children}
        </section>
    );
}

export function WalletPage() {
    const { api, wallet } = useAuth();
    const { data: bal, isLoading, isError } = useBalance(api);
    const { data: info } = useDepositInfo(api);
    const connected = wallet.kind === "connected";

    const [depositOpen, setDepositOpen] = useState(false);

    const sym = bal?.tokenSymbol ?? "USDC";
    const days = runwayDays(bal?.balance, bal?.hourlyBurnRate);
    const lowRunway = days != null && days < LOW_RUNWAY_DAYS;
    const explorerTx = (hash: string) => (info?.explorerUrl ? `${info.explorerUrl}/tx/${hash}` : undefined);

    return (
        <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-4)", maxWidth: 760 }}>
            <div>
                <h1 style={{ margin: 0 }}>Wallet</h1>
                <p style={{ margin: "var(--space-1) 0 0", color: "var(--text-secondary)" }}>
                    Your credits pay for running VMs. Buy more before your runway runs out.
                </p>
            </div>

            {isLoading && <p style={{ color: "var(--text-secondary)" }}>Loading…</p>}
            {isError && <p style={{ color: "var(--danger)" }}>Couldn't load your balance.</p>}

            {bal && (
                <>
                    <section style={card}>
                        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "flex-start", gap: "var(--space-3)", flexWrap: "wrap" }}>
                            <div>
                                <span style={{ color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Credits</span>
                                <div style={{ fontSize: "var(--text-xl)", fontFamily: "var(--font-display)", fontWeight: 600 }}>{(bal.balance ?? 0).toFixed(2)}</div>
                                <div style={{ marginTop: 4, fontSize: "var(--text-sm)", color: lowRunway ? "var(--warning)" : "var(--text-secondary)" }}>
                                    {days == null ? "No active spend" : `Runway: ${formatRunway(days)}`}
                                    {bal.hourlyBurnRate > 0 ? ` · ${rate(bal.hourlyBurnRate)}` : ""}
                                </div>
                                {(bal.ownNodesOnly ?? 0) >= 0.01 && (
                                    <div style={{ marginTop: 4, fontSize: "var(--text-sm)", color: "var(--text-secondary)" }}>
                                        {bal.ownNodesOnly!.toFixed(2)} of them earned, for VMs on DeCloud's own nodes with free templates
                                    </div>
                                )}
                            </div>
                            <button className="btn-primary" disabled={!connected || !info} onClick={() => setDepositOpen(true)}>Buy credits</button>
                        </div>

                        {!connected && <p style={{ margin: 0, color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>Connect your wallet to buy credits.</p>}
                    </section>

                    {connected && info && <EarningsSection info={info} symbol={sym} />}

                    <StatisticsSection api={api} payoutSymbol={sym} explorerTx={explorerTx} />

                    {bal.pendingDepositsList && bal.pendingDepositsList.length > 0 && (
                        <Section title="Purchases being confirmed">
                            <div style={{ display: "flex", flexDirection: "column", gap: "var(--space-2)" }}>
                                {bal.pendingDepositsList.map((d, i) => (
                                    <div key={i} style={{ display: "flex", justifyContent: "space-between", gap: "var(--space-3)", fontSize: "var(--text-sm)", flexWrap: "wrap" }}>
                                        <span style={{ ...mono, color: "var(--text-secondary)" }}>
                                            {explorerTx(d.txHash) ? <a href={explorerTx(d.txHash)} target="_blank" rel="noreferrer" style={{ color: "var(--accent)" }}>{trunc(d.txHash)}</a> : trunc(d.txHash)}
                                        </span>
                                        <span style={{ color: "var(--text-secondary)" }}>{credits(d.amount.toFixed(2))}</span>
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
                                        <span style={{ color: "var(--text-secondary)" }}>{credits((u.cost ?? 0).toFixed(4))}</span>
                                        <span style={{ color: "var(--text-tertiary)" }}>{dt(u.createdAt)}</span>
                                    </div>
                                ))}
                            </div>
                        </Section>
                    )}
                </>
            )}

            {info && (
                <section style={card}><PaymentDetails info={info} payTo={info.companyWalletAddress} symbol={sym} /></section>
            )}

            {depositOpen && <DepositModal onClose={() => setDepositOpen(false)} />}
        </div>
    );
}