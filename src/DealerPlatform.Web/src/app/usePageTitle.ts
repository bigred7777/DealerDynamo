import { useContext, useEffect } from "react";
import { useLocation } from "react-router";
import { PageTitleContext, documentTitle } from "./pageTitleContext";

/**
 * Names the current page. Every page calls this once with its name (normally the same words as its h1). The `PageTitleProvider`
 * sets `document.title` to "Page name · DealerDynamo". A page change is announced by moving focus to the page's heading (the shell
 * and the auth layout do this); the name goes to the live region only when no heading could take focus. Without a provider (a
 * component rendered alone in a test) only the document title is set.
 */
export function usePageTitle(pageName: string): void {
  const api = useContext(PageTitleContext);
  const { key } = useLocation();
  useEffect(() => {
    if (api === undefined) {
      document.title = documentTitle(pageName);
    } else {
      api.setPageName(pageName, key);
    }
  }, [api, pageName, key]);
}
