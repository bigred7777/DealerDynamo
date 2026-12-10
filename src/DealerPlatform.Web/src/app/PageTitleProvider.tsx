import { useCallback, useRef, useState, type ReactNode } from "react";
import shared from "../ui/shared.module.css";
import { PageTitleContext, documentTitle } from "./pageTitleContext";

/**
 * The one place that sets `document.title`. Pages name themselves with `usePageTitle`. When the name changes (the person went to
 * another page or step) the new name is written into a visually hidden polite live region, so screen readers announce it. The
 * first name is not announced: on a fresh load the browser reads the title itself.
 *
 * The region has no role (so it does not compete with `getByRole("status")` for toasts and spinners); tests find it by
 * `data-testid="page-announcer"`.
 */
export function PageTitleProvider({ children }: { children: ReactNode }) {
  const [announcement, setAnnouncement] = useState("");
  const current = useRef<string | undefined>(undefined);

  const setPageName = useCallback((pageName: string) => {
    document.title = documentTitle(pageName);
    const previous = current.current;
    current.current = pageName;
    if (previous !== undefined && previous !== pageName) {
      setAnnouncement(pageName);
    }
  }, []);

  return (
    <PageTitleContext value={setPageName}>
      {children}
      <div aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="page-announcer">
        {announcement}
      </div>
    </PageTitleContext>
  );
}
