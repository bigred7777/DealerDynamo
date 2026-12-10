import { useContext, useEffect } from "react";
import { PageTitleContext, documentTitle } from "./pageTitleContext";

/**
 * Names the current page. Every page calls this once with its name (normally the same words as its h1). The `PageTitleProvider`
 * sets `document.title` to "Page name · DealerDynamo" and announces the name politely when it changes. Without a provider (a
 * component rendered alone in a test) only the document title is set.
 */
export function usePageTitle(pageName: string): void {
  const setPageName = useContext(PageTitleContext);
  useEffect(() => {
    if (setPageName === undefined) {
      document.title = documentTitle(pageName);
    } else {
      setPageName(pageName);
    }
  }, [pageName, setPageName]);
}
