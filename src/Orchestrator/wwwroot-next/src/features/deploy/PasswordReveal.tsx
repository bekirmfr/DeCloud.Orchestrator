import { useState } from "react";
import { useAuth } from "../../auth/AuthProvider";
import { saveEncryptedPassword } from "../vms/walletPassword";

/**
 * One-time password reveal. Held in COMPONENT STATE ONLY — never persisted, so a
 * reload loses it (design: "must not survive reload"). The server stores only a
 * hash-equivalent; this is the single moment the user can copy it.
 */
export function PasswordReveal({ vmId, vmName, password, onDone }: { vmId: string; vmName: string; password: string; onDone: () => void }) {
    const { api, signMessage } = useAuth();
    const [copied, setCopied] = useState(false);
    const [saveState, setSaveState] = useState<"idle" | "saving" | "saved" | "error">("idle");
    const [saveErr, setSaveErr] = useState("");

    async function save() {
        setSaveState("saving"); setSaveErr("");
        try {
            await saveEncryptedPassword(api, vmId, password, signMessage);
            setSaveState("saved");
        } catch (e) {
            setSaveState("error");
            setSaveErr((e as Error)?.message || "Couldn’t save — you can still copy the password now.");
        }
    }

    return (
        <div className="dialog-overlay" style={{ display: "grid", placeItems: "center" }}>
            <div className="dialog-content" style={{ position: "static", transform: "none" }}>
                <h2 style={{ fontFamily: "var(--font-display)", fontWeight: 600 }}>Save your password</h2>
                <p style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
                    This is <strong>{vmName}</strong>’s root password. Copy it now, or save it encrypted to your
                    account so you can reveal it later (with a wallet signature) — for example to open a terminal.
                </p>
                <code style={{ display: "block", padding: "var(--space-3)", background: "var(--canvas)", border: "1px solid var(--border-strong)", borderRadius: "var(--radius)", fontFamily: "var(--font-mono)", fontSize: 14, wordBreak: "break-all" }}>
                    {password}
                </code>
                {saveState === "saved" && (
                    <p style={{ color: "var(--success)", fontSize: "var(--text-sm)", marginTop: "var(--space-2)" }}>
                        Saved — you can reveal it later from the VM page.
                    </p>
                )}
                {saveState === "error" && (
                    <p style={{ color: "var(--danger)", fontSize: "var(--text-sm)", marginTop: "var(--space-2)" }}>{saveErr}</p>
                )}
                <div style={{ display: "flex", gap: 8, justifyContent: "flex-end", flexWrap: "wrap", marginTop: "var(--space-3)" }}>
                    <button
                        className="btn-ghost"
                        onClick={() => { navigator.clipboard?.writeText(password); setCopied(true); }}
                    >
                        {copied ? "Copied" : "Copy"}
                    </button>
                    {saveState !== "saved" && (
                        <button className="btn-ghost" onClick={save} disabled={saveState === "saving"}>
                            {saveState === "saving" ? "Sign in wallet…" : "Save encrypted (sign)"}
                        </button>
                    )}
                    <button className="btn-primary" onClick={onDone}>
                        {saveState === "saved" ? "Continue" : "I’ve saved it — continue"}
                    </button>
                </div>
            </div>
        </div>
    );
}
