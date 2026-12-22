import { useCallback, useRef, useState, type ReactNode } from "react";
import * as Dialog from "@radix-ui/react-dialog";
import { useAuth } from "../../auth/AuthProvider";
import { cancelled, type AppError } from "../../api/errors";
import { Markdown } from "../marketplace/Markdown";
import { acceptTerms, fetchTerms, fetchTermsStatus, type TermsDocument } from "./termsClient";
import { TermsContext } from "./useTerms";

// One Terms of Service dialog for the whole app. Actions the server gates on
// acceptance (deploy, community template create/publish) await requireTerms()
// first, so the user reads and signs in place and the action then carries on.
// The status is asked fresh every time: a new version must be accepted again.

interface Prompt { doc: TermsDocument; settle: (accepted: boolean) => void }

export function TermsProvider({ children }: { children: ReactNode }) {
  const { api, getSigner } = useAuth();
  const [prompt, setPrompt] = useState<Prompt | null>(null);
  const [signing, setSigning] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // Two actions started together share one prompt instead of replacing it.
  const pending = useRef<Promise<void> | null>(null);

  const requireTerms = useCallback(() => {
    async function run() {
      if ((await fetchTermsStatus(api)).accepted) return;
      const doc = await fetchTerms(api);
      const accepted = await new Promise<boolean>((settle) => {
        setError(null);
        setPrompt({ doc, settle });
      });
      setPrompt(null);
      if (!accepted) throw cancelled("You need to accept the Terms of Service to continue.");
    }
    pending.current ??= run().finally(() => { pending.current = null; });
    return pending.current;
  }, [api]);

  async function onAccept() {
    if (!prompt) return;
    setSigning(true);
    setError(null);
    try {
      await acceptTerms(api, await getSigner(), prompt.doc);
      prompt.settle(true);
    } catch (e) {
      setError((e as AppError)?.message || "Couldn't record your acceptance. Please try again.");
    } finally {
      setSigning(false);
    }
  }

  return (
    <TermsContext.Provider value={requireTerms}>
      {children}
      <Dialog.Root open={!!prompt} onOpenChange={(open) => { if (!open && !signing) prompt?.settle(false); }}>
        <Dialog.Portal>
          <Dialog.Overlay className="dialog-overlay" />
          <Dialog.Content
            className="dialog-content"
            style={{ width: "min(680px, calc(100vw - 32px))", maxHeight: "calc(100dvh - 32px)" }}
            // A stray click beside the dialog must not count as declining.
            onInteractOutside={(e) => e.preventDefault()}
          >
            <Dialog.Title style={{ fontFamily: "var(--font-display)", fontWeight: 600 }}>Terms of Service</Dialog.Title>
            <Dialog.Description style={{ color: "var(--text-secondary)", fontSize: "var(--text-sm)" }}>
              Please read and accept these terms to continue. Accepting asks your wallet for a signature;
              it costs nothing and moves no funds.
            </Dialog.Description>

            <div
              tabIndex={0}
              role="region"
              aria-label="Terms of Service text"
              style={{ overflowY: "auto", minHeight: 0, padding: "var(--space-4)", background: "var(--canvas)", border: "1px solid var(--border-subtle)", borderRadius: "var(--radius)", fontSize: "var(--text-sm)", overflowWrap: "anywhere" }}
            >
              <Markdown>{prompt?.doc.text ?? ""}</Markdown>
            </div>

            {error && <p role="alert" style={{ color: "var(--danger)", fontSize: "var(--text-sm)" }}>{error}</p>}

            <div style={{ display: "flex", gap: 8, alignItems: "center", justifyContent: "flex-end", flexWrap: "wrap" }}>
              <span style={{ marginRight: "auto", color: "var(--text-tertiary)", fontSize: "var(--text-xs)" }}>
                Version {prompt?.doc.version}
              </span>
              <Dialog.Close asChild>
                <button className="btn-ghost" type="button" disabled={signing}>Decline</button>
              </Dialog.Close>
              <button className="btn-primary" type="button" onClick={() => void onAccept()} disabled={signing}>
                {signing ? "Confirm in your wallet…" : "Accept and sign"}
              </button>
            </div>
          </Dialog.Content>
        </Dialog.Portal>
      </Dialog.Root>
    </TermsContext.Provider>
  );
}
