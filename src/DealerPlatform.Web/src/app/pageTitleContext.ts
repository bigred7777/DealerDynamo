import { createContext } from "react";

/** The product name every document title ends with. */
export const productName = "DealerDynamo";

/** A page's document title: "Page name · DealerDynamo". */
export function documentTitle(pageName: string): string {
  return `${pageName} · ${productName}`;
}

/** Provided by `PageTitleProvider`. */
export interface PageTitleApi {
  /** Records the current page's name and sets the document title. `locationKey` is the router location's key. */
  setPageName(pageName: string, locationKey: string): void;
  /** Whether this is still the app's first page (the one the browser loaded) and the person has not moved away from it yet. */
  isFirstPage(locationKey: string): boolean;
  /** Writes the current page's name into the polite live region: for when no heading could take focus. */
  announcePage(): void;
}

export const PageTitleContext = createContext<PageTitleApi | undefined>(undefined);
