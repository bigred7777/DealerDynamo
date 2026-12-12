import { useContext, useEffect, useRef, type ReactNode } from "react";
import { Link, useLocation, useMatch } from "react-router";
import shared from "../ui/shared.module.css";
import { cx } from "../ui/cx";
import { PageTitleContext } from "./pageTitleContext";
import styles from "./Shell.module.css";

/** The id of the console's <main>, the skip link's target. */
export const mainContentId = "main-content";

/**
 * Marks the element (with `tabIndex={-1}`) that should take focus on this change of page instead of the h1. Set it only for the
 * render that follows such a change: `DealerLayout` marks a tab's h2 when the person moves between the tabs of one dealer.
 */
export const navigationFocusAttribute = "data-navigation-focus";

/**
 * A menu link. The current page is `aria-current="page"`; a page inside its section (a dealer's page) is `aria-current="true"`.
 * `end`: only the exact page counts (an area's overview at its root, which every other page of the area is "inside"). `after`: shown
 * inside the link after its name, such as an unread count (part of the link's name, so give it words for screen readers). Leave it
 * out when there is nothing to show: a space goes before it.
 */
export function MenuLink({ to, end = false, after, children }: { to: string; end?: boolean; after?: ReactNode; children: string }) {
  const exact = useMatch({ path: to, end: true });
  const within = useMatch({ path: to, end: false });
  const current = exact !== null ? "page" : !end && within !== null ? "true" : undefined;
  return (
    <Link to={to} aria-current={current} className={styles.menuLink}>
      {children}
      {after !== undefined && after !== null && <> {after}</>}
    </Link>
  );
}

/** A menu entry for something not available yet: text, not a link; the visible "(coming)" and the hidden words say so. */
export function ComingMenuItem({ children }: { children: string }) {
  return (
    <span className={styles.menuDisabled}>
      {children}
      <span className={shared.visuallyHidden}>, not available yet</span>
    </span>
  );
}

export interface ConsoleFrameProps {
  /** The product line at the top of the menu (for example "DealerDynamo" and the part of the app). */
  product: ReactNode;
  /** The menu's list items (`<li>`), inside the "Main menu" navigation landmark; null for no menu at all (no empty landmark). */
  menu: ReactNode;
  /** The signed-in person and "Sign out", at the foot of the menu; null for none (staff viewing as a dealer). */
  account: ReactNode;
  /**
   * Shown above the menu and the page, full width (the view-as banner), in a region landmark named `label`. Leave it out for none:
   * nothing is rendered for it (no empty landmark).
   */
  banner?: { label: string; content: ReactNode } | undefined;
  /** The page. */
  children: ReactNode;
}

/**
 * The frame of the staff console and of the dealer administration area: a skip link, the dark side menu (product line, menu,
 * account) and the <main> the pages render into, with an optional banner above menu and page.
 *
 * On every change of page (path, not query string) focus moves to the page's h1, which is how screen readers hear the new page, or to
 * an element the page marked with `navigationFocusAttribute` (a dealer's tab heading when only the tab changed).
 * When the page has no heading yet, focus goes to <main> and the page name is announced through the live region instead. On the
 * app's first page (a fresh load) focus is left alone, so the skip link is the first Tab stop; after signing in it moves as usual.
 * Pages name themselves with `usePageTitle`.
 */
export function ConsoleFrame({ product, menu, account, banner, children }: ConsoleFrameProps) {
  const { pathname } = useLocation();
  const titles = useContext(PageTitleContext);
  const mainRef = useRef<HTMLElement>(null);
  const handledPathname = useRef<string | undefined>(undefined);

  // Runs after the new page's own effects, so its heading and title are in place. Only a new path counts as a new page.
  useEffect(() => {
    const main = mainRef.current;
    if (main === null || handledPathname.current === pathname) return;
    handledPathname.current = pathname;
    if (titles?.isFirstPage() === true) return;
    const heading = main.querySelector<HTMLElement>(`[${navigationFocusAttribute}]`) ?? main.querySelector<HTMLElement>("h1[tabindex]");
    heading?.focus();
    if (heading === null || document.activeElement !== heading) {
      main.focus();
      titles?.announcePage();
    }
  }, [pathname, titles]);

  return (
    <div className={cx(styles.layout, banner !== undefined && styles.layoutWithBanner)}>
      <a
        href={`#${mainContentId}`}
        className={styles.skipLink}
        onClick={(event) => {
          // Focus <main> directly: following the fragment would not move focus in every browser, and would change the address.
          event.preventDefault();
          mainRef.current?.focus();
        }}
      >
        Skip to main content
      </a>
      {banner !== undefined && (
        <section aria-label={banner.label} className={styles.banner}>
          {banner.content}
        </section>
      )}
      <header className={styles.sidebar}>
        <p className={styles.product}>{product}</p>
        {menu !== null && (
          <nav aria-label="Main menu">
            <ul className={styles.menu}>{menu}</ul>
          </nav>
        )}
        {account !== null && <div className={styles.account}>{account}</div>}
      </header>
      <main id={mainContentId} ref={mainRef} tabIndex={-1} className={styles.main}>
        {children}
      </main>
    </div>
  );
}
