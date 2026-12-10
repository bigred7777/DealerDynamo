import { useContext, useEffect, useRef, type ReactNode } from "react";
import { Link, Outlet, useLocation, useMatch } from "react-router";
import shared from "../ui/shared.module.css";
import { SignOutButton } from "./guardViews";
import { PageTitleContext } from "./pageTitleContext";
import { paths } from "./paths";
import styles from "./Shell.module.css";
import { useAuth } from "./useAuth";

/** The id of the console's <main>, the skip link's target. */
export const mainContentId = "main-content";

/**
 * Marks the element (with `tabIndex={-1}`) that should take focus on this change of page instead of the h1. Set it only for the
 * render that follows such a change: `DealerLayout` marks a tab's h2 when the person moves between the tabs of one dealer.
 */
export const navigationFocusAttribute = "data-navigation-focus";

/** A menu link. The current page is `aria-current="page"`; a page inside its section (a dealer's page) is `aria-current="true"`. */
function MenuLink({ to, children }: { to: string; children: string }) {
  const exact = useMatch({ path: to, end: true });
  const within = useMatch({ path: to, end: false });
  const current = exact !== null ? "page" : within !== null ? "true" : undefined;
  return (
    <Link to={to} aria-current={current} className={styles.menuLink}>
      {children}
    </Link>
  );
}

/**
 * The staff console's frame: a skip link, the side menu (Dealers; Chat, not available yet), the signed-in operator's email and
 * "Sign out", and the <main> the pages render into (`children`, else the matched child route).
 *
 * On every change of page (path, not query string) focus moves to the page's h1, which is how screen readers hear the new page, or to
 * an element the page marked with `navigationFocusAttribute` (a dealer's tab heading when only the tab changed).
 * When the page has no heading yet, focus goes to <main> and the page name is announced through the live region instead. On the
 * app's first page (a fresh load) focus is left alone, so the skip link is the first Tab stop; after signing in it moves as usual.
 * Pages name themselves with `usePageTitle`. Used as the layout route of the staff routes, inside `RequireStaff`.
 */
export function Shell({ children }: { children?: ReactNode }) {
  const { operator } = useAuth();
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
    <div className={styles.layout}>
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
      <header className={styles.sidebar}>
        <p className={styles.product}>
          DealerDynamo <span className={styles.productArea}>Staff</span>
        </p>
        <nav aria-label="Main menu">
          <ul className={styles.menu}>
            <li>
              <MenuLink to={paths.dealers}>Dealers</MenuLink>
            </li>
            <li>
              {/* Not a link: there is nothing to open yet. The visible "(coming)" and the hidden words say it is not available. */}
              <span className={styles.menuDisabled}>
                Chat (coming)
                <span className={shared.visuallyHidden}>, not available yet</span>
              </span>
            </li>
          </ul>
        </nav>
        <div className={styles.account}>
          {operator?.email !== null && operator?.email !== undefined && (
            <p className={styles.signedInAs}>
              Signed in as <span className={styles.email}>{operator.email}</span>
            </p>
          )}
          <SignOutButton />
        </div>
      </header>
      <main id={mainContentId} ref={mainRef} tabIndex={-1} className={styles.main}>
        {children ?? <Outlet />}
      </main>
    </div>
  );
}
