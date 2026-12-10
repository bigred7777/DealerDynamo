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
  /**
   * Whether the app is still on its first page as loaded: no other location and no other page name has been shown since. Any
   * navigation, any step that renames the page, and a recovery (for example "Try again" leading to the real page) end it for good.
   */
  isFirstPage(): boolean;
  /** Writes the current page's name into the polite live region: for when no heading could take focus. */
  announcePage(): void;
}

export const PageTitleContext = createContext<PageTitleApi | undefined>(undefined);
