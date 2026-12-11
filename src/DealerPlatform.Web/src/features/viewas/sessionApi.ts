import { readApi } from "../../api/client";
import { toApiError } from "../../api/problem";
import type { components } from "../../api/schema";
import { clockOffset } from "../../app/serverClock";
import { dealerKey } from "../dealers/useDealer";
import type { ViewAsClock } from "./clock";
import type { ViewAsSession } from "./sessionStore";
import { sessionLifetimeMs, sessionMaximumMs } from "./timing";

export type OpenSession = components["schemas"]["OpsImpersonationSessionView"];

/** What the session list read gives: the dealer's open sessions (newest first) and the server clock's offset at that moment. */
export interface SessionList {
  sessions: OpenSession[];
  offsetMs: number;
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
  return { sessions: data, offsetMs: offsetOf(response, clock) };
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
