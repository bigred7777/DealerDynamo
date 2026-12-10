import { useMemo, useRef, useState, type ReactNode } from "react";
import shared from "../ui/shared.module.css";
import { PageTitleContext, documentTitle, type PageTitleApi } from "./pageTitleContext";

/**
 * The one place that sets `document.title`. Pages name themselves with `usePageTitle`.
 *
 * Announcing a page change: focus moving to the new page's heading is how screen readers hear it, so the name is normally not
 * written anywhere else (it would be read twice). When focus has to fall back to <main> because the page has no heading yet, the
 * shell calls `announcePage()`, which writes the name into a visually hidden polite live region.
 *
 * It also remembers the first page the app showed (the first location that names a page, so a page reached through the `/`
 * redirect counts), so the shell can leave focus alone on a fresh load, where the skip link must be the first Tab stop. That holds
 * only until the person first moves: coming back to that page later (Back or Forward) moves focus as usual.
 *
 * The region has no role (so it does not compete with `getByRole("status")` for toasts and spinners); tests find it by
 * `data-testid="page-announcer"`.
 */
export function PageTitleProvider({ children }: { children: ReactNode }) {
  const [announcement, setAnnouncement] = useState("");
  const current = useRef<string | undefined>(undefined);
  const firstKey = useRef<string | undefined>(undefined);
  const firstName = useRef<string | undefined>(undefined);
  // Set once a page is named at any other location or with any other name, and never reset. Back or Forward to the first page's
  // history entry restores its key, but by then the person has moved and the page must be announced (focused) like any other.
  // A new name at the same location (a step of a form, or the page shown after "Try again" on the unavailable page) counts too.
  const leftFirstPage = useRef(false);

  const api = useMemo<PageTitleApi>(
    () => ({
      setPageName(pageName, locationKey) {
        document.title = documentTitle(pageName);
        firstKey.current ??= locationKey;
        firstName.current ??= pageName;
        if (locationKey !== firstKey.current || pageName !== firstName.current) leftFirstPage.current = true;
        if (current.current !== pageName) {
          current.current = pageName;
          // A new page: an earlier announcement no longer applies.
          setAnnouncement("");
        }
      },
      isFirstPage() {
        return !leftFirstPage.current;
      },
      announcePage() {
        if (current.current !== undefined) setAnnouncement(current.current);
      },
    }),
    [],
  );

  return (
    <PageTitleContext value={api}>
      {children}
      <div aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="page-announcer">
        {announcement}
      </div>
    </PageTitleContext>
  );
}
