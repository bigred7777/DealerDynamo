import { useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { ApiError } from "../../api/problem";
import { NotFoundPage } from "../../app/NotFoundPage";
import { PageTitlePrefixContext } from "../../app/pageTitlePrefix";
import { isTenantId, paths } from "../../app/paths";
import { Shell } from "../../app/Shell";
import { useAuth } from "../../app/useAuth";
import { usePageTitle } from "../../app/usePageTitle";
import { Banner, ErrorState, PageHeader, Spinner, useToast, type Tone } from "../../ui";
import { areaRights, type ViewAsArea } from "../admin/area/AdminAreaContext";
import { AdminAreaProvider } from "../admin/area/AdminAreaProvider";
import { AdminShell } from "../admin/area/AdminShell";
import type { SessionEndReason } from "../admin/area/sessionEnd";
import { useAdminOverview } from "../admin/area/useAdminOverview";
import { dealerKey, useDealer } from "../dealers/useDealer";
import { systemClock, type ViewAsClock } from "./clock";
import { mineOf, readSessionList, sessionFromList, sessionListKey, stillLive } from "./sessionApi";
import { forgetSession, isRemembered, noteViewMounted, rememberSession, sessionFor, type ViewAsSession } from "./sessionStore";
import { StartViewAs } from "./StartViewAs";
import { useTimeLeft } from "./useTimeLeft";
import { ViewAsBanner } from "./ViewAsBanner";
import { viewAsEndedState } from "./viewAsEnded";
import styles from "./ViewAsRoute.module.css";
import { leftToast, startTitle, unnamedDealer } from "./viewAsWords";

export interface ViewAsRouteProps {
  /** Tests: a clock (and timers) they move by hand. Default the real one. */
  clock?: ViewAsClock | undefined;
}

/**
 * The route element of `/view-as/:tenantId/*`, inside `RequireStaff` and outside the staff shell: the dealer's administration area as
 * the dealer sees it, under the view's banner (`ViewAsProvider`). An address whose id is not a tenant id gets the not-found page.
 * Keyed by the dealer: another dealer's address starts afresh, with nothing of the previous one.
 */
export function ViewAsRoute({ clock = systemClock }: ViewAsRouteProps) {
  const { tenantId } = useParams();
  if (!isTenantId(tenantId)) {
    return (
      <Shell>
        <NotFoundPage />
      </Shell>
    );
  }
  const id = tenantId.toLowerCase();
  return <ViewAsProvider key={id} tenantId={id} clock={clock} />;
}

export interface ViewAsProviderProps {
  /** Lower case. */
  tenantId: string;
  clock: ViewAsClock;
}

/**
 * Staff viewing `tenantId` as the dealer. The session is kept in memory only (`sessionStore`). With none in memory (a reload, a
 * duplicated tab, an address typed or pasted), the dealer's open sessions are read once: the staff member's own resumes; none gives the
 * start form in place, inside the staff shell. With a session: the area in view-as mode (`AdminAreaProvider` with `viewAsArea`: no
 * keys, settings, no clearing) under `AdminShell` and the banner.
 */
export function ViewAsProvider({ tenantId, clock }: ViewAsProviderProps) {
  const auth = useAuth();
  const operatorId = auth.operator?.id;
  const [session, setSession] = useState<ViewAsSession | undefined>(() => sessionFor(tenantId, operatorId));
  // A session arriving after this view has gone (a late start or renewal) is not kept: memory would hold a session nobody shows.
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const keep = useCallback(
    (next: ViewAsSession) => {
      if (operatorId === undefined || !mounted.current) return;
      rememberSession(next, operatorId);
      setSession(next);
    },
    [operatorId],
  );
  if (session === undefined) {
    return <ViewAsGate tenantId={tenantId} clock={clock} onSession={keep} />;
  }
  return <ViewAsSessionView tenantId={tenantId} clock={clock} session={session} onChange={keep} />;
}

function GateLoading() {
  usePageTitle("View as dealer admin");
  return (
    <Shell>
      <div className={styles.loading}>
        <Spinner label="Opening the view" showLabel />
      </div>
    </Shell>
  );
}

function GateFailed({ onRetry }: { onRetry: () => void }) {
  usePageTitle("View as dealer admin");
  return (
    <Shell>
      <PageHeader title="View as dealer admin" breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label: "View as dealer admin" }]} />
      <ErrorState title="The view could not be opened" detail="Something went wrong. Try again." onRetry={onRetry} />
    </Shell>
  );
}

function GateClosed({ tenantId, name }: { tenantId: string; name: string }) {
  const title = startTitle(name);
  usePageTitle(title);
  return (
    <Shell>
      <PageHeader title={title} breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label: name, to: paths.dealer(tenantId) }, { label: "View as dealer admin" }]} />
      <Banner tone="neutral" title="This dealer is closed">
        <p className={styles.line}>Closing cannot be undone, so no one can view it as the dealer.</p>
      </Banner>
      <p className={styles.line}>
        <Link to={paths.dealer(tenantId)}>Go to the dealer&apos;s page</Link>
      </p>
    </Shell>
  );
}

/**
 * No session in memory: one read of the open sessions (and the dealer, for its name and status: staff reads, not audited). The
 * staff member's own open session resumes, from that first answer only; after it, a session appearing (a start whose answer was lost)
 * is offered by the start form, never taken on by itself.
 */
function ViewAsGate({ tenantId, clock, onSession }: { tenantId: string; clock: ViewAsClock; onSession: (session: ViewAsSession) => void }) {
  const navigate = useNavigate();
  const dealer = useDealer(tenantId);
  const list = useQuery({
    queryKey: sessionListKey(tenantId),
    queryFn: ({ signal }) => readSessionList(tenantId, clock, signal),
    staleTime: 0,
    gcTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const mine = mineOf(list.data);
  const [resumable, setResumable] = useState(true);
  if (resumable && list.data !== undefined && mine === undefined) {
    setResumable(false);
  }
  const resume = resumable && mine !== undefined && list.data !== undefined ? sessionFromList(tenantId, mine, list.data.offsetMs) : undefined;
  useEffect(() => {
    if (resume !== undefined) onSession(resume);
  }, [resume, onSession]);

  const notFound = [dealer.result.error, list.error].some((error) => error instanceof ApiError && error.status === 404);
  if (notFound) {
    return (
      <Shell>
        <NotFoundPage />
      </Shell>
    );
  }
  const signingOut = [dealer.result.error, list.error].some((error) => error instanceof ApiError && error.status === 401);
  if ((dealer.result.isError || list.isError) && !signingOut) {
    return (
      <GateFailed
        onRetry={() => {
          if (dealer.result.isError) void dealer.result.refetch();
          if (list.isError) void list.refetch();
        }}
      />
    );
  }
  const tenant = dealer.tenant;
  if (tenant === undefined || list.data === undefined || resume !== undefined) {
    return <GateLoading />;
  }
  if (tenant.status === "Closed") {
    return <GateClosed tenantId={tenantId} name={tenant.name} />;
  }
  return (
    <Shell>
      <StartViewAs
        tenant={tenant}
        frame="page"
        clock={clock}
        onCancel={() => {
          void navigate(paths.dealer(tenantId));
        }}
        onReady={onSession}
      />
    </Shell>
  );
}

/** Resolves once no mutation is running (a settings save already sent has its answer). */
function writesSettled(queryClient: QueryClient): Promise<void> {
  return new Promise((resolve) => {
    let unsubscribe: () => void = () => undefined;
    const check = () => {
      if (queryClient.isMutating() > 0) return false;
      unsubscribe();
      resolve();
      return true;
    };
    if (check()) return;
    unsubscribe = queryClient.getMutationCache().subscribe(() => {
      check();
    });
  });
}

interface SessionViewProps {
  tenantId: string;
  clock: ViewAsClock;
  session: ViewAsSession;
  onChange: (session: ViewAsSession) => void;
}

/**
 * A view under `session`. Ways it ends:
 * - Stop (the banner): ended on the server, forgotten, the dealer's page with a toast.
 * - A refusal of an area request with a session end reason (`onSessionLost`, once per session) or the end of the time by the clock:
 *   forgotten, and the dealer's page with the notice for the reason (router state `viewAsEnded`), which takes focus. The area's
 *   pages and cached data go with the area (its provider removes them when it unmounts); a form's typed value is never sent.
 * - Leaving by navigation: forgotten here, kept on the server (it ends by itself; "Carry on viewing" finds it), said in a toast with
 *   the time left.
 * - Sign-out, or a sign-in change in another tab: `AuthProvider` forgets every session; nothing is said.
 */
function ViewAsSessionView({ tenantId, clock, session, onChange }: SessionViewProps) {
  const auth = useAuth();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const toast = useToast();
  const stopping = useRef(false);
  // "Stop and return to staff console" was pressed: its answer leaves the view (`leave`); nothing else may stop or change it meanwhile.
  const stopPressed = useRef(false);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  const stop = useCallback(
    (reason: SessionEndReason) => {
      // While a Stop is on its way, a refusal (`impersonation-ended`, the Stop's own doing) is the stop completing: its answer leaves.
      if (stopping.current || stopPressed.current || !mounted.current) return;
      stopping.current = true;
      forgetSession(tenantId);
      if (reason === "tenant-closed") void queryClient.invalidateQueries({ queryKey: dealerKey(tenantId) });
      void navigate(paths.dealer(tenantId), { replace: true, state: viewAsEndedState(reason) });
    },
    [tenantId, queryClient, navigate],
  );

  const leave = useCallback(
    (message: string, tone?: Tone) => {
      if (stopping.current || !mounted.current) return;
      stopping.current = true;
      forgetSession(tenantId);
      void navigate(paths.dealer(tenantId), { replace: true });
      toast.show(message, tone === undefined ? undefined : { tone });
    },
    [tenantId, navigate, toast],
  );

  /** Stop was pressed: forgotten at once, so leaving before its answer says nothing about the view staying open. */
  const pressStop = useCallback(() => {
    stopPressed.current = true;
    forgetSession(tenantId);
  }, [tenantId]);

  const isStopped = useCallback(() => stopping.current || stopPressed.current || !mounted.current, []);

  /** A renewal (or a later end found by the list): ignored once the view is stopping or has gone. */
  const change = useCallback(
    (next: ViewAsSession) => {
      if (isStopped()) return;
      onChange(next);
    },
    [isStopped, onChange],
  );

  const viewerName = auth.operator?.email ?? null;
  // The area's rights in view-as mode (`areaRights.viewAs`): no keys, settings, no clearing. Built here rather than with
  // `viewAsArea()`: the React compiler's lint refuses passing `stop` (which reads refs) to a function called during render.
  const value = useMemo<ViewAsArea>(
    () => ({ mode: "viewAs", tenantId, sessionId: session.sessionId, viewerName, onSessionLost: stop, ...areaRights.viewAs }),
    [tenantId, session.sessionId, viewerName, stop],
  );

  return (
    <AdminAreaProvider value={value}>
      <ViewAsFrame
        tenantId={tenantId}
        clock={clock}
        session={session}
        onChange={change}
        stop={stop}
        leave={leave}
        pressStop={pressStop}
        isStopped={isStopped}
      />
    </AdminAreaProvider>
  );
}

interface FrameProps extends SessionViewProps {
  stop: (reason: SessionEndReason) => void;
  leave: (message: string, tone?: Tone) => void;
  pressStop: () => void;
  /** The view is stopping (or Stop was pressed), or has gone. */
  isStopped: () => boolean;
}

function ViewAsFrame({ tenantId, clock, session, onChange, stop, leave, pressStop, isStopped }: FrameProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const overview = useAdminOverview();
  const name = overview.data?.name ?? unnamedDealer;
  const msLeft = useTimeLeft(session.expiresAt, session.offsetMs, clock);

  // For the departure check, which runs after this view has gone.
  const latest = useRef({ name, session, toast });
  useEffect(() => {
    latest.current = { name, session, toast };
  });

  useEffect(() => {
    const release = noteViewMounted(tenantId);
    const sessionId = latest.current.session.sessionId;
    return () => {
      release();
      queueMicrotask(() => {
        if (!release()) return;
        // Stopped, lost or signed out: already forgotten, and said (or not) by whoever ended it.
        if (!isRemembered(tenantId, sessionId)) return;
        forgetSession(tenantId, sessionId);
        const { name: left, session: kept, toast: toasts } = latest.current;
        toasts.show(leftToast(left, kept.expiresAt - (clock.now().getTime() + kept.offsetMs)));
      });
    };
  }, [tenantId, clock]);

  // The end of the time, by the clock: no request is made for it. A settings save already sent is waited for (its answer says
  // whether it was saved), then the list is read once: the staff member's session renewed in another tab carries on.
  const expiring = useRef(false);
  const expired = msLeft <= 0;
  useEffect(() => {
    if (!expired || expiring.current) return;
    expiring.current = true;
    void (async () => {
      await writesSettled(queryClient);
      if (isStopped()) return;
      const fresh = await readSessionList(tenantId, clock).catch(() => undefined);
      if (isStopped()) return;
      // The server lists it as live (renewed in another tab, or this browser's clock is off): carry on with its time.
      const live = stillLive(tenantId, latest.current.session.sessionId, fresh, clock);
      if (live !== undefined) {
        expiring.current = false;
        onChange(live);
        return;
      }
      stop("impersonation-expired");
    })();
  }, [expired, queryClient, tenantId, clock, onChange, stop, isStopped]);

  return (
    <PageTitlePrefixContext value={overview.data === undefined ? "Viewing as the dealer" : `Viewing as ${name}`}>
      <AdminShell
        banner={
          <ViewAsBanner
            name={name}
            suspended={overview.data?.status === "Suspended"}
            session={session}
            msLeft={msLeft}
            clock={clock}
            onRenewed={onChange}
            onLost={stop}
            onLeave={leave}
            onStopPressed={pressStop}
            isStopped={isStopped}
          />
        }
      />
    </PageTitlePrefixContext>
  );
}
