import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { useLocation, useNavigate } from "react-router";
import { api, resetAntiforgery } from "../api/client";
import { problemType, toApiError } from "../api/problem";
import { markSessionEnded, markSessionStarted, onUnauthorized } from "../api/queryClient";
import { endSecondStep, hasSecondStep } from "../features/auth/signInFlow";
import { forgetViewAsSessions } from "../features/viewas/sessionStore";
import { ToastContext } from "../ui/Toast/toastContext";
import { AuthContext, signedInAccount, type AuthContextValue, type MeResponse, type Operator, type SignedOutReason } from "./authContext";
import { forgetAllStoreChoices } from "./crmStoreChoice";
import { paths } from "./paths";
import { RealtimeProvider, type RealtimeHandle, type RealtimeSession } from "./RealtimeProvider";

/** How long a sign-out request may take before it is given up (the person leaves either way). */
export const signOutTimeoutMs = 10_000;

/** The longest a sign-out waits for the tasks registered with `beforeSignOut`, together. */
export const beforeSignOutTimeoutMs = 2_000;
import { clearReturnPath, isAuthPath, pauseGuardedPaths, rememberReturnPath, resumeGuardedPaths } from "./returnPath";

/** Router state the sign-in page reads to explain why the person is there. Holds no secret. */
export interface SignInNotice {
  notice?: "sessionEnded" | "signOutIncomplete";
}

type Snapshot =
  | { state: "loading" }
  // `ending`: the session has just ended and the app is on its way to the sign-in page (see `endingSession`).
  | { state: "signedOut"; signedOutReason?: SignedOutReason | undefined; ending?: true }
  | { state: "staff"; operator: Operator }
  | { state: "dealerUser"; user: MeResponse };

const mfaEnrollmentRequired = problemType("mfa-enrollment-required");

/** The signed-in account a snapshot is about (kind and id), or undefined when nobody is. */
function accountKey(snapshot: Snapshot): string | undefined {
  if (snapshot.state === "staff") return `staff:${snapshot.operator.id}`;
  if (snapshot.state === "dealerUser") return `dealer:${snapshot.user.userId}`;
  return undefined;
}

/**
 * The channel on which this browser's tabs tell each other that the session changed. A message is one of these two words and
 * nothing else: no account, no address. "ended": a tab signed out or found its session expired. "started": a tab signed in.
 */
export const sessionChannelName = "dp-session";
type SessionMessage = "ended" | "started";

/**
 * How long to wait for the sign-in page to arrive after a session ends before taking the person there again. A navigation can be
 * superseded (another navigation in the same moment) or held up; without this the guards would show their loading state forever.
 */
export const signInArrivalTimeoutMs = 1000;

/** The reason a refused probe gives, or undefined for a plain 401 (nobody signed in). */
function refusalReason(response: Response, body: unknown): SignedOutReason | undefined {
  const error = toApiError(response, body);
  if (error.status === 401) return undefined;
  if (error.type === mfaEnrollmentRequired) return "enrollmentRequired";
  if (error.status === 403) return "accessDenied";
  return "unavailable";
}

/**
 * Who is signed in: `GET /ops/me` 200 means staff; otherwise `GET /api/me` 200 means a dealership user; both 401 means signed out.
 * A restricted session (password done, authenticator not set up) gets 403 `mfa-enrollment-required` from both.
 */
async function probe(): Promise<Snapshot> {
  try {
    const ops = await api.GET("/ops/me");
    if (ops.data !== undefined && ops.response.ok) {
      return { state: "staff", operator: { id: ops.data.accountId, email: ops.data.email } };
    }
    const opsReason = refusalReason(ops.response, ops.error);
    if (opsReason === "enrollmentRequired" || opsReason === "unavailable") {
      return { state: "signedOut", signedOutReason: opsReason };
    }
    const me = await api.GET("/api/me");
    if (me.data !== undefined && me.response.ok) {
      return { state: "dealerUser", user: me.data };
    }
    // A 403 from /ops/me alone (a dealership user's session) says nothing: /api/me's answer decides.
    return { state: "signedOut", signedOutReason: refusalReason(me.response, me.error) };
  } catch {
    return { state: "signedOut", signedOutReason: "unavailable" };
  }
}

/**
 * Provides `useAuth()`. Checks who is signed in when it mounts and on `refresh()`. Registers the app's one `onUnauthorized`
 * handler: a 401 while signed in means the session ended, so it remembers the page, clears cached data and goes to `/sign-in`,
 * from where the person returns to that page after signing in again. A 401 while not signed in (the probes on the sign-in pages)
 * is the normal signed-out case and is ignored. Must be inside the router and the query client provider.
 */
export function AuthProvider({ children }: { children: ReactNode }) {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const location = useLocation();
  const [snapshot, setSnapshot] = useState<Snapshot>({ state: "loading" });

  // Read by the 401 handler and the async actions, which outlive a render.
  const snapshotRef = useRef<Snapshot>(snapshot);
  // navigate changes identity with every pathname; reading it (and the location) through refs lets the 401 handler be
  // registered once and keeps signOut and the context value stable across navigations.
  const locationRef = useRef(location);
  const navigateRef = useRef(navigate);
  const signingOutRef = useRef(false);
  const probeRunRef = useRef(0);
  // Set when a session ends (expiry or sign-out): the query cache is cleared once the page that was using it has gone, on arrival at
  // the sign-in page. Clearing it while that page is still mounted would make its queries fetch again: after an expiry that is
  // another 401, and after a sign-out whose request failed (the server session still valid) it would put the previous session's
  // data back into the cleared cache.
  const clearOnArrivalRef = useRef(false);
  const arrivalTimerRef = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  // Toasts belong to the session that showed them. The provider is optional, so AuthProvider also works in tests that render none.
  const toasts = useContext(ToastContext);
  const toastsRef = useRef(toasts);

  useEffect(() => {
    locationRef.current = location;
    navigateRef.current = navigate;
  }, [location, navigate]);

  useEffect(() => {
    toastsRef.current = toasts;
  }, [toasts]);

  const apply = useCallback((next: Snapshot) => {
    snapshotRef.current = next;
    setSnapshot(next);
    if (next.state === "staff" || next.state === "dealerUser") {
      // Signed in again: guards may remember pages for signed-out visitors once more (see signOut).
      resumeGuardedPaths();
    }
  }, []);

  /** Drops the `ending` flag, keeping the rest of the signed-out state. */
  const endEnding = useCallback(() => {
    const current = snapshotRef.current;
    if (current.state === "signedOut" && current.ending === true) {
      apply({ state: "signedOut", signedOutReason: current.signedOutReason });
    }
  }, [apply]);

  /**
   * Checks, after `signInArrivalTimeoutMs`, that the sign-in page arrived. If not: clear the cache now (the guards have replaced
   * the old page with their loading state, so nothing refetches) and go to sign-in again. If that does not arrive either, drop the
   * `ending` flag so the guards stop waiting and send the person to sign-in themselves.
   */
  const expectArrival = useCallback(
    (notice: SignInNotice) => {
      const schedule = (attempt: number) => {
        clearTimeout(arrivalTimerRef.current);
        arrivalTimerRef.current = setTimeout(() => {
          const current = snapshotRef.current;
          if (!(current.state === "signedOut" && current.ending === true)) return;
          if (clearOnArrivalRef.current) {
            clearOnArrivalRef.current = false;
            queryClient.clear();
          }
          if (attempt > 1) {
            // The guards take over from here. They must not replace an expiry's account-bound return path with the page the
            // person was taken to, nor remember anything for the next person after a sign-out: no guard saves until a sign-in.
            pauseGuardedPaths();
            endEnding();
          }
          void navigateRef.current(paths.signIn, { replace: true, state: notice });
          if (attempt === 1) schedule(2);
        }, signInArrivalTimeoutMs);
      };
      schedule(1);
    },
    [queryClient, endEnding],
  );

  useEffect(
    () => () => {
      clearTimeout(arrivalTimerRef.current);
    },
    [],
  );

  /**
   * The session has ended: later answers to its mutations are dropped (`markSessionEnded`), its toasts are dismissed, guards wait
   * (`ending`), and the person is taken to sign-in, where the query cache is cleared on arrival.
   */
  // The signed-in account whose data the query cache may hold: set when one is applied, forgotten when its session ends.
  const cacheAccountRef = useRef<string | undefined>(undefined);

  /**
   * A check (`refresh`) found that the account this tab was signed in as has gone (nobody, someone else, or the account refused): its
   * session is over, as after an expiry, but the guard page the new state shows is the right page, so there is no trip to sign-in.
   * Later answers to its writes are dropped, its views as a dealer and toasts forgotten, and the query cache cleared now, so nothing it
   * read (chat above all) is shown to whoever comes next.
   */
  const endSessionInPlace = useCallback(() => {
    markSessionEnded();
    forgetViewAsSessions();
    toastsRef.current?.dismissAll();
    resetAntiforgery();
    cacheAccountRef.current = undefined;
    queryClient.clear();
    // The CRM store kept in this tab belongs to the session too (sessionStorage outlives it).
    forgetAllStoreChoices();
  }, [queryClient]);

  const leaveForSignIn = useCallback(
    (notice: SignInNotice) => {
      cacheAccountRef.current = undefined;
      markSessionEnded();
      // Views as a dealer belong to this sign-in: forgotten in memory (they end by themselves on the server).
      forgetViewAsSessions();
      toastsRef.current?.dismissAll();
      apply({ state: "signedOut", ending: true });
      resetAntiforgery();
      // The CRM store kept in this tab, whichever area the person was in (the query cache is cleared on arrival at sign-in).
      forgetAllStoreChoices();
      clearOnArrivalRef.current = true;
      const navigated = navigateRef.current(paths.signIn, { replace: true, state: notice });
      expectArrival(notice);
      return navigated;
    },
    [apply, expectArrival],
  );

  // The session's realtime connection (see RealtimeProvider), stopped first thing on sign-out.
  const realtimeRef = useRef<RealtimeHandle>(null);
  // Work to do on sign-out while the session still exists (see `beforeSignOut`).
  const signOutTasksRef = useRef(new Set<() => Promise<void>>());
  const beforeSignOut = useCallback((task: () => Promise<void>) => {
    const tasks = signOutTasksRef.current;
    tasks.add(task);
    return () => {
      tasks.delete(task);
    };
  }, []);

  // One channel per provider (per tab). A BroadcastChannel never delivers a message to the object that posted it, so a tab does
  // not hear itself. Browsers without it simply do not tell their other tabs.
  const channelRef = useRef<BroadcastChannel | undefined>(undefined);
  const heardRef = useRef<(message: unknown) => void>(() => undefined);
  useEffect(() => {
    if (typeof BroadcastChannel === "undefined") return undefined;
    const channel = new BroadcastChannel(sessionChannelName);
    channelRef.current = channel;
    channel.onmessage = (event: MessageEvent<unknown>) => {
      heardRef.current(event.data);
    };
    return () => {
      channelRef.current = undefined;
      channel.close();
    };
  }, []);
  const announce = useCallback((message: SessionMessage) => {
    channelRef.current?.postMessage(message);
  }, []);

  const refresh = useCallback(async () => {
    probeRunRef.current += 1;
    const run = probeRunRef.current;
    const next = await probe();
    // A later check (or a sign-out) has started since: its answer wins.
    if (run === probeRunRef.current) {
      const previous = cacheAccountRef.current;
      const nextAccount = accountKey(next);
      // "Unavailable" says nothing about who is signed in: the cache waits for an answer that does (the same account keeps it).
      const unknown = next.state === "signedOut" && next.signedOutReason === "unavailable";
      if (previous !== undefined && nextAccount !== previous && !unknown) {
        endSessionInPlace();
      }
      // Nobody is signed in, for a known reason: any session this tab had is over, even one that ended while the tab was not running
      // (expired overnight, a restored tab), so the CRM store it kept goes too. A live session found again (a reload) keeps it.
      if (next.state === "signedOut" && !unknown) {
        forgetAllStoreChoices();
      }
      if (nextAccount !== undefined) {
        cacheAccountRef.current = nextAccount;
      }
      apply(next);
    }
  }, [apply, endSessionInPlace]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  useEffect(
    () =>
      onUnauthorized(() => {
        const current = snapshotRef.current;
        const account = signedInAccount({
          state: current.state,
          operator: current.state === "staff" ? current.operator : undefined,
          user: current.state === "dealerUser" ? current.user : undefined,
        });
        if (signingOutRef.current) {
          return;
        }
        if (account === undefined) {
          // A restricted session (password done, authenticator not set up) can expire too. Ending the restricted state here, for a
          // 401 from any request, keeps the sign-in pages from sending the person back to enrolment, which would fetch, get 401 and
          // loop. A second request answering 401 finds a plain signed-out state and is ignored.
          if (current.state === "signedOut" && current.signedOutReason === "enrollmentRequired") {
            probeRunRef.current += 1;
            void leaveForSignIn({ notice: "sessionEnded" });
            announce("ended");
          }
          return;
        }
        probeRunRef.current += 1;
        // Tied to this account: a different person signing in next goes to their own start page.
        rememberReturnPath(locationRef.current, account.role, account.id);
        void leaveForSignIn({ notice: "sessionEnded" });
        announce("ended");
      }),
    [leaveForSignIn, announce],
  );

  const sessionStarted = useCallback(
    (restricted?: "enrollmentRequired") => {
      markSessionStarted();
      // Also covered by the generation tag (`sessionFor`); kept so `isRemembered`, which has no tag, agrees after a sign-in.
      forgetViewAsSessions();
      resetAntiforgery();
      // A new session starts with no CRM store kept from an earlier one in this tab.
      forgetAllStoreChoices();
      if (restricted !== undefined) {
        // A restricted session: known from the sign-in answer, without a role check. A check still on its way (from before the
        // sign-in) no longer counts. From here a 401 or another tab's message ends this session like any other.
        probeRunRef.current += 1;
        apply({ state: "signedOut", signedOutReason: restricted });
      }
      announce("started");
    },
    [announce, apply],
  );

  // Another tab says the browser's session changed. This tab's own session, if it has one, is over: the cookies now belong to
  // nobody or to whoever signed in there. It is ended exactly as an expiry is, and nothing is announced in return (the tab that
  // spoke already told everyone), so tabs cannot set each other off.
  useEffect(() => {
    heardRef.current = (message: unknown) => {
      if (message !== "ended" && message !== "started") return;
      const current = snapshotRef.current;
      // This tab is itself signing out, or is already on its way to sign-in: nothing more to end.
      if (signingOutRef.current || (current.state === "signedOut" && current.ending === true)) return;
      const account = signedInAccount({
        state: current.state,
        operator: current.state === "staff" ? current.operator : undefined,
        user: current.state === "dealerUser" ? current.user : undefined,
      });
      // Mid-flow: a restricted session (authenticator not set up yet), or a password accepted and a code still to enter.
      const midFlow = (current.state === "signedOut" && current.signedOutReason === "enrollmentRequired") || hasSecondStep();
      if (account !== undefined || midFlow) {
        probeRunRef.current += 1;
        if (account !== undefined) {
          rememberReturnPath(locationRef.current, account.role, account.id);
        }
        endSecondStep();
        void leaveForSignIn({ notice: "sessionEnded" });
        return;
      }
      if (message === "started") {
        // Nobody was signed in here, and now someone is: a write still waiting here belongs to the signed-out visitor, the token
        // too, and the sign-in form is out of date. Check who is signed in.
        markSessionStarted();
        // As in `sessionStarted`: the generation tag covers `sessionFor`; this keeps `isRemembered` in agreement.
        forgetViewAsSessions();
        resetAntiforgery();
        // Whatever an earlier account of this tab left in the cache (a session refused here, then checked) is not the new one's.
        cacheAccountRef.current = undefined;
        queryClient.clear();
        forgetAllStoreChoices();
        void refresh();
      } else if (current.state === "loading") {
        // The first check may have been answered before the other tab's session ended: check again.
        void refresh();
      }
    };
  }, [leaveForSignIn, refresh, queryClient]);

  // Keyed on the location object, not the pathname: a replace to /sign-in from /sign-in is still an arrival. The page that used the
  // data has unmounted by now (guards wait while `endingSession` is true), so nothing refetches and nothing refills the cache.
  useEffect(() => {
    if (!isAuthPath(location.pathname)) return;
    if (clearOnArrivalRef.current) {
      clearOnArrivalRef.current = false;
      queryClient.clear();
    }
    clearTimeout(arrivalTimerRef.current);
    endEnding();
  }, [location, queryClient, endEnding]);

  // Once a signed-in person is on an ordinary page again, the remembered page has served its purpose.
  useEffect(() => {
    if ((snapshot.state === "staff" || snapshot.state === "dealerUser") && !isAuthPath(location.pathname)) {
      clearReturnPath();
    }
  }, [snapshot.state, location.pathname]);

  const signOut = useCallback(async () => {
    signingOutRef.current = true;
    // Signing out does not reach an open WebSocket (the server reads the cookie on the handshake only): the connection is stopped
    // here, before the logout request, and the state change below would stop it again.
    realtimeRef.current?.stopNow();
    // Then the registered tasks (chat clears the user's status), waited for at most two seconds together: the logout must not wait on them.
    const tasks = [...signOutTasksRef.current];
    if (tasks.length > 0) {
      let giveUp: ReturnType<typeof setTimeout> | undefined;
      await Promise.race([
        // Each task starts on its own turn, so one that throws before returning a promise is a failure like any other, not a stop.
        Promise.allSettled(tasks.map((task) => Promise.resolve().then(task))),
        new Promise<void>((resolve) => {
          giveUp = setTimeout(resolve, beforeSignOutTimeoutMs);
        }),
      ]);
      clearTimeout(giveUp);
    }
    let finished = false;
    // A sign-out that hangs is given up after 10 seconds: the person still leaves, told it may not have finished.
    const controller = new AbortController();
    const timer = setTimeout(() => {
      controller.abort();
    }, signOutTimeoutMs);
    try {
      const { response } = await api.POST("/api/account/logout", { signal: controller.signal });
      finished = response.ok;
    } catch {
      finished = false;
    } finally {
      clearTimeout(timer);
    }
    // Cleared here whether or not the server answered. The query cache is cleared on arrival at the sign-in page, as after an expiry.
    probeRunRef.current += 1;
    clearReturnPath();
    // Until someone signs in again, a page reached afterwards (for example with Back) is not remembered for the next person.
    pauseGuardedPaths();
    endSecondStep();
    const left = leaveForSignIn(finished ? {} : { notice: "signOutIncomplete" });
    if (finished) {
      // Only when the server confirmed it: otherwise the other tabs' session may still be good, and they find out by themselves.
      announce("ended");
    }
    await left;
    signingOutRef.current = false;
  }, [leaveForSignIn, announce]);

  const value = useMemo<AuthContextValue>(
    () => ({
      state: snapshot.state,
      operator: snapshot.state === "staff" ? snapshot.operator : undefined,
      user: snapshot.state === "dealerUser" ? snapshot.user : undefined,
      signedOutReason: snapshot.state === "signedOut" ? snapshot.signedOutReason : undefined,
      endingSession: snapshot.state === "signedOut" && snapshot.ending === true,
      sessionStarted,
      refresh,
      signOut,
      beforeSignOut,
    }),
    [snapshot, sessionStarted, refresh, signOut, beforeSignOut],
  );

  // One connection per signed-in account: staff to the staff hub (viewing as a dealer included), a dealership user to theirs.
  const realtimeSession = useMemo<RealtimeSession | undefined>(() => {
    if (snapshot.state === "staff") return { kind: "staff", accountId: snapshot.operator.id };
    if (snapshot.state === "dealerUser") return { kind: "dealer", accountId: snapshot.user.userId };
    return undefined;
  }, [snapshot]);

  return (
    <AuthContext value={value}>
      <RealtimeProvider session={realtimeSession} ref={realtimeRef}>
        {children}
      </RealtimeProvider>
    </AuthContext>
  );
}
