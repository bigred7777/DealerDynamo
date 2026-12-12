import { currentSessionGeneration } from "../../api/queryClient";

/**
 * An impersonation session this tab is using to view a dealer as the dealer. Times are the server's (milliseconds); `offsetMs` is how
 * far the server's clock was ahead of the tab's injected clock when the session was last read or changed (`app/serverClock`).
 */
export interface ViewAsSession {
  /** Lower case. */
  tenantId: string;
  sessionId: string;
  expiresAt: number;
  /** The latest the session can be renewed to: 8 hours after its start. */
  capAt: number;
  offsetMs: number;
}

interface Stored extends ViewAsSession {
  /** The staff member who started it. */
  operatorId: string;
  /** The staff sign-in session it belongs to (`currentSessionGeneration`): a sign-out or sign-in in any tab moves it on. */
  generation: number;
}

/**
 * The sessions in memory, by dealer: this module's own map, nothing else. Never browser storage, a cookie, the address, router
 * state, a log or an error. A reload empties it; the view then finds the staff member's open session through the server's list.
 */
const sessions = new Map<string, Stored>();

const keyOf = (tenantId: string) => tenantId.toLowerCase();

/** Keeps `session` for its dealer, for the staff member `operatorId` in the current staff sign-in session. */
export function rememberSession(session: ViewAsSession, operatorId: string): void {
  sessions.set(keyOf(session.tenantId), { ...session, tenantId: keyOf(session.tenantId), operatorId, generation: currentSessionGeneration() });
}

/**
 * The session kept for `tenantId`, if it belongs to `operatorId` and to the current staff sign-in session; one that does not is
 * forgotten and not returned (another person signed in, or the session ended and began again).
 */
export function sessionFor(tenantId: string, operatorId: string | undefined): ViewAsSession | undefined {
  const stored = sessions.get(keyOf(tenantId));
  if (stored === undefined) return undefined;
  if (operatorId === undefined || stored.operatorId !== operatorId || stored.generation !== currentSessionGeneration()) {
    sessions.delete(keyOf(tenantId));
    return undefined;
  }
  return { tenantId: stored.tenantId, sessionId: stored.sessionId, expiresAt: stored.expiresAt, capAt: stored.capAt, offsetMs: stored.offsetMs };
}

/** Whether the session `sessionId` is still the one kept for `tenantId`. */
export function isRemembered(tenantId: string, sessionId: string): boolean {
  return sessions.get(keyOf(tenantId))?.sessionId === sessionId;
}

/** Forgets the session kept for `tenantId` (only `sessionId`, when given). */
export function forgetSession(tenantId: string, sessionId?: string): void {
  const stored = sessions.get(keyOf(tenantId));
  if (stored !== undefined && (sessionId === undefined || stored.sessionId === sessionId)) {
    sessions.delete(keyOf(tenantId));
  }
}

/** Forgets every session: called when the staff sign-in session ends or another begins (`AuthProvider`), and between tests. */
export function forgetViewAsSessions(): void {
  sessions.clear();
}

/** Views mounted per dealer: a remount in the same commit (StrictMode) is not a departure (see `ViewAsRoute`). */
const mountedViews = new Map<string, number>();

/** A view of `tenantId` mounted; returns the release, which tells whether no view of that dealer is mounted any more. */
export function noteViewMounted(tenantId: string): () => boolean {
  const key = keyOf(tenantId);
  mountedViews.set(key, (mountedViews.get(key) ?? 0) + 1);
  let released = false;
  return () => {
    if (!released) {
      released = true;
      mountedViews.set(key, Math.max((mountedViews.get(key) ?? 1) - 1, 0));
    }
    const left = (mountedViews.get(key) ?? 0) === 0;
    if (left) mountedViews.delete(key);
    return left;
  };
}

/** For tests: everything this module holds, sessions and mounted views. */
export function resetViewAsState(): void {
  sessions.clear();
  mountedViews.clear();
}
