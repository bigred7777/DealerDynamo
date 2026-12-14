import { useEffect, useId, useRef, useState } from "react";
import { Link, NavLink, Outlet, useMatch, useParams } from "react-router";
import { ApiError, NetworkError } from "../../api/problem";
import { NotFoundPage } from "../../app/NotFoundPage";
import { dealerTabs, isTenantId, paths, routePatterns } from "../../app/paths";
import { mainContentId, navigationFocusAttribute } from "../../app/ConsoleFrame";
import { usePageTitle } from "../../app/usePageTitle";
import { useViewerToday } from "../../app/useViewerToday";
import { Banner, ErrorState, PageHeader, Pill, Spinner } from "../../ui";
import { cx } from "../../ui/cx";
import shared from "../../ui/shared.module.css";
import { accountState } from "../../app/accountState";
import styles from "./DealerLayout.module.css";
import { InviteFailedBanner } from "./InviteFailedBanner";
import { PeopleAndAccess } from "./PeopleAndAccess";
import { OnboardingActionsProvider } from "../onboarding/OnboardingActionsProvider";
import type { ViewAsClock } from "../viewas/clock";
import { ViewAsButton } from "../viewas/ViewAsButton";
import { ViewAsEndedNotice } from "../viewas/ViewAsEndedNotice";
import { StatusDialog } from "./StatusDialog";
import { StatusMenu } from "./StatusMenu";
import type { TenantStatus } from "./statusChanges";
import { useDealer, type DealerPageContext, type TenantDetail } from "./useDealer";

export interface DealerLayoutProps {
  /** The viewer's local today (trial pill, trial end rule, tab pages). Tests pass a fixed one; the app leaves it out (kept current). */
  today?: Date | undefined;
  /** Tests: the clock of "View as dealer admin" (a view's time left). Default the real one. */
  viewAsClock?: ViewAsClock | undefined;
}

const dealersCrumb = { label: "Dealers", to: paths.dealers };

function focusHeading() {
  document.getElementById(mainContentId)?.querySelector<HTMLElement>("h1")?.focus();
}

function storesText(count: number): string {
  if (count === 0) return "No stores";
  return count === 1 ? "1 store" : `${String(count)} stores`;
}

/** While the dealer loads (and while a 401 hands over to sign-in): a spinner, no heading yet (the shell then focuses <main>). */
function DealerLoading() {
  usePageTitle("Dealer");
  return (
    <div className={styles.loading}>
      <Spinner label="Loading dealer" showLabel />
    </div>
  );
}

/** The dealer could not be loaded: access wording for a 403, otherwise the error with "Try again" for failures that may pass. */
function DealerFailed({ error, onRetry }: { error: unknown; onRetry: () => void }) {
  usePageTitle("Dealer not loaded");
  const refused = error instanceof ApiError && error.status === 403;
  const retry = !(error instanceof ApiError && error.status < 500);
  const detail = refused
    ? "If you think you should, ask whoever manages staff accounts."
    : error instanceof ApiError || error instanceof NetworkError
      ? error.message
      : "Something went wrong. Try again.";
  return (
    <>
      <PageHeader title="Dealer not loaded" breadcrumb={[dealersCrumb, { label: "Dealer" }]} />
      <ErrorState
        title={refused ? "You do not have access to this dealer" : "The dealer could not be loaded"}
        detail={detail}
        onRetry={retry ? onRetry : undefined}
      />
    </>
  );
}

/** The dealer's page once it has loaded: header, account state, tabs, the tab's page and the status dialog. */
function DealerLoaded({ tenant, today: fixedToday, viewAsClock }: { tenant: TenantDetail; today: Date | undefined; viewAsClock: ViewAsClock | undefined }) {
  // Any route under a tab (a nested page too) belongs to that tab: the pattern ends in a splat.
  const tab = useMatch(`${routePatterns.dealer}/:tab/*`)?.params.tab;
  const tabLabel = dealerTabs.find((item) => item.tab === tab)?.label;
  usePageTitle(tabLabel === undefined ? tenant.name : `${tenant.name} · ${tabLabel}`);
  const today = useViewerToday(fixedToday);
  const [dialog, setDialog] = useState<TenantStatus | undefined>(undefined);
  const menuButtonRef = useRef<HTMLButtonElement>(null);
  const tabHeadingId = useId();
  const isClosed = tenant.status === "Closed";
  const context: DealerPageContext = { today };

  // Focus on a change of page: arriving at the dealer, the shell focuses the h1 (the dealer's name). Moving between its tabs, the
  // tab's h2 is marked for the shell instead, so the person lands on the part that changed. Tab pages never move focus themselves.
  const [shownTab, setShownTab] = useState({ tab, switched: false });
  if (shownTab.tab !== tab) setShownTab({ tab, switched: true });

  const account = accountState(tenant, today);

  // Opened while the shell had to put focus on <main> (no heading yet while loading): the heading takes it now.
  useEffect(() => {
    if (document.activeElement === document.getElementById(mainContentId)) focusHeading();
  }, []);

  // A status dialog gives focus back to "Change status" when it closes. When the dealer has become Closed (closed here, or found
  // closed by a refused change), that button goes, and focus with it: the heading takes it instead. The cache update that removes
  // the button can land just before or just after the dialog closes, so this waits for both.
  const [closedAtOpen] = useState(isClosed);
  useEffect(() => {
    const focusLost = document.activeElement === null || document.activeElement === document.body;
    if (dialog === undefined && isClosed && !closedAtOpen && focusLost) focusHeading();
  }, [dialog, isClosed, closedAtOpen]);

  const closeDialog = () => {
    setDialog(undefined);
  };

  return (
    <>
      <PageHeader
        title={tenant.name}
        breadcrumb={[dealersCrumb, { label: tenant.name }]}
        actions={
          <div className={styles.actions}>
            {/* Every status, Closed included: staff may always read the conversation. The visible words lead the name (WCAG 2.5.3). */}
            <Link to={paths.staffChat.dealer(tenant.id)} className={styles.chatLink}>
              Open chat<span className={shared.visuallyHidden}>, {tenant.name}</span>
            </Link>
            {!isClosed && (
              <>
                <ViewAsButton tenant={tenant} clock={viewAsClock} />
                <StatusMenu
                  status={tenant.status}
                  buttonRef={menuButtonRef}
                  onChoose={(target) => {
                    setDialog(target);
                  }}
                />
              </>
            )}
          </div>
        }
      />
      <div className={styles.summary}>
        <Pill tone={account.tone}>{account.text}</Pill>
        <span>{storesText(tenant.rooftops.length)}</span>
      </div>
      {/* Not keyed: the whole page is keyed by the dealer (DealerLayout), so the notice starts again for another dealer. */}
      <ViewAsEndedNotice tenantName={tenant.name} />
      {isClosed && (
        <Banner tone="neutral" title="This dealer is closed">
          <p className={styles.line}>
            Closing cannot be undone, so nothing about this dealer can be changed and no one can view it as the dealer. You can still
            look at its details here.
          </p>
        </Banner>
      )}
      {/* Not for a Closed dealer either: nothing can be sent for it (the server answers 409 tenant-closed). */}
      {!isClosed && <InviteFailedBanner key={tenant.id} tenantId={tenant.id} tenantName={tenant.name} />}
      {/* Not for a Closed dealer: nothing about it can be changed (the server refuses every people write with 409 tenant-closed). */}
      {!isClosed && <PeopleAndAccess key={`people-${tenant.id}`} tenant={tenant} />}
      <nav aria-label="Dealer sections">
        <ul className={styles.tabs}>
          {dealerTabs.map((item) => (
            <li key={item.tab}>
              <NavLink to={paths.dealerTab(tenant.id, item.tab)} className={({ isActive }) => cx(styles.tab, isActive && styles.current)}>
                {item.label}
              </NavLink>
            </li>
          ))}
        </ul>
      </nav>
      <section aria-labelledby={tabHeadingId} className={styles.panel}>
        {tabLabel !== undefined && (
          <h2
            id={tabHeadingId}
            tabIndex={-1}
            className={styles.tabHeading}
            {...(shownTab.switched ? { [navigationFocusAttribute]: "" } : {})}
          >
            {tabLabel}
          </h2>
        )}
        {/* The dealer's onboarding actions outlive a tab change; keyed by the dealer, so nothing carries over to another. */}
        <OnboardingActionsProvider key={tenant.id}>
          <Outlet context={context} />
        </OnboardingActionsProvider>
      </section>
      {dialog !== undefined && <StatusDialog tenant={tenant} target={dialog} today={today} onClose={closeDialog} onChanged={closeDialog} />}
    </>
  );
}

/** One dealer's page, for a `tenantId` that is a tenant id. */
function DealerPage({ tenantId, today, viewAsClock }: { tenantId: string; today: Date | undefined; viewAsClock: ViewAsClock | undefined }) {
  const { tenant, result } = useDealer(tenantId);
  // `/dealers/:tenantId` itself (the index route) only redirects to the texting tab (passing router state on): render nothing of the
  // page there, so the invitation banner reads and clears its state once, on the tab. The dealer is already being fetched for it.
  const onIndex = useMatch(routePatterns.dealer) !== null;
  if (onIndex) return <Outlet />;
  if (tenant !== undefined) return <DealerLoaded tenant={tenant} today={today} viewAsClock={viewAsClock} />;
  const error = result.error;
  if (error instanceof ApiError && error.status === 404) return <NotFoundPage />;
  if (result.isPending || (error instanceof ApiError && error.status === 401)) return <DealerLoading />;
  return (
    <DealerFailed
      error={error}
      onRetry={() => {
        void result.refetch();
      }}
    />
  );
}

/**
 * The layout route of `/dealers/:tenantId`: a dealer's page. An address whose id is not a tenant id (a UUID) gets the not-found
 * page without asking the API; an unknown dealer (404) gets it too; other failures show an error inside the shell, with "Try again"
 * where it may help. While loading, a spinner.
 *
 * Once loaded: the breadcrumb "Dealers / {name}", the name as the page heading, the account pill (as in the dealer list) and the
 * number of stores, "Open chat" (the dealer's support conversation, for every status), "View as dealer admin" and the "Change status"
 * menu (neither for a Closed dealer, which instead shows "This dealer is closed"), the notice after a view as the dealer was stopped (`ViewAsEndedNotice`), the
 * invitation banner from the new-dealer page, "People and access" (the dealer's people by name, with "Send invitation again" for
 * administrators who have not accepted yet, "Invite an administrator", "Make administrator" and "Reset two-factor"; `PeopleAndAccess`;
 * not for a Closed dealer), the tabs as links (`nav` "Dealer sections", the current one `aria-current="page"`),
 * the tab's name as an h2, and the tab's own page (the child route, with `useDealerPage()` context `{ today }`). The tab pages render
 * only once the dealer has loaded; they read it with `useDealer`.
 * The document title is "{name} · {tab}". Everything is keyed by the dealer id, so nothing (banner, dialog) carries over to
 * another dealer.
 */
export function DealerLayout({ today, viewAsClock }: DealerLayoutProps) {
  const { tenantId } = useParams();
  if (!isTenantId(tenantId)) return <NotFoundPage />;
  return <DealerPage key={tenantId.toLowerCase()} tenantId={tenantId} today={today} viewAsClock={viewAsClock} />;
}
