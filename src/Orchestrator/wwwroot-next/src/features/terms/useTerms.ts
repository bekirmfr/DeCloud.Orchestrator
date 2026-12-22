import { createContext, useContext } from "react";

/**
 * Resolves once the connected wallet has accepted the current terms, asking the
 * user first if needed. Rejects if they decline or the terms can't be loaded.
 */
export type RequireTerms = () => Promise<void>;

export const TermsContext = createContext<RequireTerms | null>(null);

export function useRequireTerms(): RequireTerms {
  const requireTerms = useContext(TermsContext);
  if (!requireTerms) throw new Error("useRequireTerms must be used within <TermsProvider>");
  return requireTerms;
}
