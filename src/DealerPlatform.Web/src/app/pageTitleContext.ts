import { createContext } from "react";

/** The product name every document title ends with. */
export const productName = "DealerDynamo";

/** A page's document title: "Page name · DealerDynamo". */
export function documentTitle(pageName: string): string {
  return `${pageName} · ${productName}`;
}

/** Set by `PageTitleProvider`: records the current page's name. */
export const PageTitleContext = createContext<((pageName: string) => void) | undefined>(undefined);
