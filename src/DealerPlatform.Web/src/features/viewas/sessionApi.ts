import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import type { components } from "../../api/schema";
import { clockOffset, rawClockOffset } from "../../app/serverClock";
import { dealerKey } from "../dealers/useDealer";
import type { ViewAsClock } from "./clock";
import type { ViewAsSession } from "./sessionStore";
import { sessionLifetimeMs, sessionMaximumMs } from "./timing";

export type OpenSession = components["schemas"]["OpsImpersonationSessionView"];

/** What the session list read gives: the dealer's open sessions (newest first) and the server clock's offset at that moment. */
export interface SessionList {
  sessions: OpenSession[];
  offsetMs: number;
  /** The offset however large (`offsetMs` ignores one beyond an hour); undefined without a `Date` header. */
  rawOffsetMs: number | undefined;
}

/** The dealer's open sessions (`GET /ops/tenants/{id}/impersonation`), under the dealer's key: a status change refreshes it too. */
export const sessionListKey = (tenantId: string) => [...dealerKey(tenantId), "viewAsSessions"] as const;

/** How far the server's clock is ahead of `clock`, from an answer's `Date` header (0 without one, or beyond an hour). */
export function offsetOf(response: Response, clock: ViewAsClock): number {
  return clockOffset(response.headers.get("Date"), clock.now().getTime());
}

/** Reads the dealer's open sessions. A staff read: no impersonation headers (the client refuses them on /ops anyway); not audited. */
export async function readSessionList(tenantId: string, clock: ViewAsClock, signal?: AbortSignal): Promise<SessionList> {
  const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/impersonation", {
    params: { path: { tenantId } },
    ...(signal === undefined ? {} : { signal }),
  });
  if (data === undefined || !response.ok) throw toApiError(response, error);
  const readAt = clock.now().getTime();
  const date = response.headers.get("Date");
  return { sessions: data, offsetMs: clockOffset(date, readAt), rawOffsetMs: rawClockOffset(date, readAt) };
}

/** The newest open session the calling staff member started (the list is newest first). */
export function mineOf(list: SessionList | undefined): OpenSession | undefined {
  return list?.sessions.find((s) => s.mine);
}

/** Whether another staff member has an open session for the dealer. */
export function othersViewing(list: SessionList | undefined): boolean {
  return list?.sessions.some((s) => !s.mine) ?? false;
}

/** A listed session of mine, as the view keeps it. */
export function sessionFromList(tenantId: string, open: OpenSession, offsetMs: number): ViewAsSession {
  return {
    tenantId: tenantId.toLowerCase(),
    sessionId: open.sessionId,
    expiresAt: Date.parse(open.expiresAt),
    capAt: Date.parse(open.startedAt) + sessionMaximumMs,
    offsetMs,
  };
}

/** A session just started: the server sets its end 30 minutes after its start, so the start (and the 8-hour cap) follow from it. */
export function sessionFromStart(tenantId: string, started: { sessionId: string; expiresAt: string }, offsetMs: number): ViewAsSession {
  const expiresAt = Date.parse(started.expiresAt);
  return { tenantId: tenantId.toLowerCase(), sessionId: started.sessionId, expiresAt, capAt: expiresAt - sessionLifetimeMs + sessionMaximumMs, offsetMs };
}

/**
 * The staff member's session `sessionId` as a list answer shows it, when the view's own clock said it had ended. The list shows only
 * live sessions, so the server says it is not over: it is taken with the offset of that answer, however large (a browser clock more
 * than an hour off is ignored by `offsetMs`), so its time left is the server's. Without a `Date` header nothing tells the time left:
 * it is given one minute, and checked again then. Undefined when the list does not show it (it is over).
 */
export function stillLive(tenantId: string, sessionId: string, list: SessionList | undefined, clock: ViewAsClock): ViewAsSession | undefined {
  const listed = list?.sessions.find((s) => s.mine && s.sessionId === sessionId);
  if (list === undefined || listed === undefined) return undefined;
  const now = clock.now().getTime();
  const expiresAt = Date.parse(listed.expiresAt);
  const offsetMs = list.rawOffsetMs ?? expiresAt - now - 60_000;
  const session = sessionFromList(tenantId, listed, offsetMs);
  return session.expiresAt - (now + session.offsetMs) > 0 ? session : undefined;
}
