import { createContext } from "react";

/**
 * Words put before every page name under this provider, so the document title reads "{prefix} · {page} · DealerDynamo". Staff
 * viewing as a dealer get "Viewing as {dealer}" (the view's own provider). Without a provider: no prefix.
 */
export const PageTitlePrefixContext = createContext<string | undefined>(undefined);
