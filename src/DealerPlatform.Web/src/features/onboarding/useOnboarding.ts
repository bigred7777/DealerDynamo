import { useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useRef } from "react";
import { readApi } from "../../api/client";
import { ApiError, toApiError } from "../../api/problem";
import { dealerKey, useDealer } from "../dealers/useDealer";
import type { Entitlement } from "../limits/limitRows";
import { entitlementsKey, fetchEntitlements, limitsKey } from "../limits/useContractLimits";
import { isDealerOwned as dealerOwned } from "./onboardingModel";
import { pollInterval, type StepStatus } from "./onboardingStatus";
import type { Channel, Connection, TrackView } from "./types";

/** The onboarding query (`GET /ops/tenants/{tenantId}/onboarding`), under the dealer's key so a status change refreshes it too. */
export const onboardingKey = (tenantId: string) => [...dealerKey(tenantId), "onboarding"] as const;
/** The dealer's connections, shared with the Contract limits tab (same request, same key). */
export const connectionsKey = (tenantId: string) => [...limitsKey(tenantId), "connections"] as const;

/**
 * What the onboarding query holds: the tracks, when they were read by the injected clock (`readAt`, milliseconds), and how far the
 * server's clock is ahead of the injected one (`offsetMs`, from the response's `Date` header; 0 without one).
 */
/** The reads of any dealer's onboarding so far in this page load (see `OnboardingData.serial`); only ever goes up. */
let readCount = 0;

export interface OnboardingData {
  tracks: TrackView[];
  readAt: number;
  offsetMs: number;
  /** Counts the reads (1 and up, across every page and remount): tells one read from a later one whatever the clock says. */
  serial: number;
}

/**
 * The three reads a wizard needs, all loaded. A `WizardLayout` takes this, so a wizard cannot be shown before the connections are
 * in (the "Twilio account" step would read Not started, then Done).
 */
export interface OnboardingReady {
  tracks: TrackView[];
  connections: Connection[];
  entitlements: Entitlement[];
  /** When the onboarding was last read, by the injected clock (milliseconds). */
  readAt: number;
  /** Counts the reads (see `OnboardingData.serial`). */
  readSerial: number;
  /** The server's time as the page knows it now: the injected clock plus the offset seen at the last read. */
  serverNow: () => Date;
}

/**
 * Which step statuses decide polling: the steps on screen, worked out from the latest tracks and connections at the server's time.
 * Called on every poll decision.
 */
export type WatchSteps = (tracks: readonly TrackView[], connections: readonly Connection[], serverNow: Date) => readonly StepStatus[];

export interface UseOnboardingOptions {
  /** The clock (tests fix it). The only source of time for the polling rule, `readAt` and `isDealerOwned`. */
  now: () => Date;
  /** The steps on screen, for the polling rule. Read from a ref, so a new function each render is fine. */
  watch: WatchSteps;
}

/** Why the last re-read failed while data is on screen: `forbidden` (403) or `failed` (anything else). */
export type RefreshProblem = "forbidden" | "failed";

/** An offset beyond this is not believed (a wrong `Date` header, a proxy's cache): treated as none. */
export const maxClockOffsetMs = 60 * 60_000;

/** How far the server's clock (its `Date` header) is ahead of the injected one at `readAt`; 0 without a header or beyond an hour. */
export function clockOffset(dateHeader: string | null, readAt: number): number {
  const server = dateHeader === null ? Number.NaN : Date.parse(dateHeader);
  if (Number.isNaN(server)) return 0;
  const offset = server - readAt;
  return Math.abs(offset) > maxClockOffsetMs ? 0 : offset;
}

/**
 * A dealer's onboarding, for the wizard tabs. Three reads, each under `dealerKey(tenantId)`:
 * - the onboarding (`onboardingKey`): polled while a step on screen (`watch`) is running (every 15 s) or waiting on the provider
 *   (every 60 s), otherwise not, and never for a Closed dealer. Polling pauses while the browser tab is hidden (TanStack's default);
 *   the data is always stale, so returning to the tab re-reads at once. A failed poll keeps the data (`refreshProblem` says so; it
 *   does not change from poll to poll, so a page's announcer says it once, and it clears when a read succeeds again).
 * - the connections (`connectionsKey`): the "Twilio account" step and the mode. Not polled; refreshed by the actions that change them.
 * - the contract limits (`entitlementsKey`, shared with the Contract limits tab): the mode before any connection, and the contract.
 *
 * `ready` is all three, loaded (undefined until then); `isDealerOwned(channel)` is the server's rule (undefined until loaded);
 * `refetch()` re-reads the onboarding only ("Refresh now"); `lastRefreshed` is `readAt` by the injected clock (0 before).
 */
export function useOnboarding(tenantId: string, { now, watch }: UseOnboardingOptions) {
  const { isClosed } = useDealer(tenantId);
  const watchRef = useRef(watch);
  const nowRef = useRef(now);
  const closedRef = useRef(isClosed);
  const connectionsRef = useRef<readonly Connection[]>([]);

  const overview = useQuery({
    queryKey: onboardingKey(tenantId),
    queryFn: async ({ signal }): Promise<OnboardingData> => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/onboarding", { params: { path: { tenantId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      const readAt = nowRef.current().getTime();
      readCount += 1;
      return { tracks: data.tracks, readAt, offsetMs: clockOffset(response.headers.get("Date"), readAt), serial: readCount };
    },
    // Always stale: returning to the browser tab (or to this dealer tab) re-reads at once, so the page catches up after a pause.
    staleTime: 0,
    refetchInterval: (query) => {
      const data = query.state.data;
      if (data === undefined || closedRef.current) return false;
      return pollInterval(watchRef.current(data.tracks, connectionsRef.current, new Date(nowRef.current().getTime() + data.offsetMs)));
    },
  });
  const connections = useQuery({
    queryKey: connectionsKey(tenantId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/connections", { params: { path: { tenantId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 30_000,
  });
  const entitlements = useQuery({
    queryKey: entitlementsKey(tenantId),
    queryFn: ({ signal }) => fetchEntitlements(tenantId, signal),
    staleTime: 30_000,
  });

  useEffect(() => {
    watchRef.current = watch;
    nowRef.current = now;
    closedRef.current = isClosed;
    connectionsRef.current = connections.data ?? [];
  });

  const connectionList = connections.data;
  const entitlementList = entitlements.data;
  const data = overview.data;
  const isDealerOwned = useCallback(
    (channel: Channel): boolean | undefined =>
      connectionList === undefined || entitlementList === undefined ? undefined : dealerOwned(channel, connectionList, entitlementList, nowRef.current()),
    [connectionList, entitlementList],
  );
  const ready = useMemo<OnboardingReady | undefined>(
    () =>
      data === undefined || connectionList === undefined || entitlementList === undefined
        ? undefined
        : {
            tracks: data.tracks,
            connections: connectionList,
            entitlements: entitlementList,
            readAt: data.readAt,
            readSerial: data.serial,
            serverNow: () => new Date(nowRef.current().getTime() + data.offsetMs),
          },
    [data, connectionList, entitlementList],
  );
  const { refetch } = overview;
  const refetchOverview = useCallback(() => refetch(), [refetch]);

  let refreshProblem: RefreshProblem | undefined;
  if (overview.isError && data !== undefined) {
    refreshProblem = overview.error instanceof ApiError && overview.error.status === 403 ? "forbidden" : "failed";
  }

  return {
    ready,
    /** The tracks as last read; undefined until the first read succeeds. */
    tracks: data?.tracks,
    overview,
    connections,
    entitlements,
    isDealerOwned,
    refetch: refetchOverview,
    lastRefreshed: data?.readAt ?? 0,
    refreshProblem,
  };
}
