import { useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useRef } from "react";
import { readApi } from "../../api/client";
import { ApiError, toApiError } from "../../api/problem";
import { dealerKey } from "../dealers/useDealer";
import { entitlementsKey, fetchEntitlements, limitsKey } from "../limits/useContractLimits";
import { isDealerOwned as dealerOwned, wizardSteps } from "./onboardingModel";
import { pollInterval, type StepStatus } from "./onboardingStatus";
import { onboardingTracks } from "./stepCatalog";
import type { Channel, TrackView } from "./types";

/** The onboarding query (`GET /ops/tenants/{tenantId}/onboarding`), under the dealer's key so a status change refreshes it too. */
export const onboardingKey = (tenantId: string) => [...dealerKey(tenantId), "onboarding"] as const;
/** The dealer's connections, shared with the Contract limits tab (same request, same key). */
export const connectionsKey = (tenantId: string) => [...limitsKey(tenantId), "connections"] as const;

/**
 * Which step statuses decide polling: the steps on screen. Called with the latest tracks and the injected `now` on every poll
 * decision. The default watches every step of every track.
 */
export type WatchSteps = (tracks: readonly TrackView[], now: Date) => readonly StepStatus[];

const watchAll: WatchSteps = (tracks, now) =>
  onboardingTracks.flatMap((track) =>
    (tracks.find((t) => t.track === track)?.units ?? []).flatMap((unit) => wizardSteps(tracks, [], track, unit.rooftopId, now).map((s) => s.status)),
  );

export interface UseOnboardingOptions {
  /** The clock (tests fix it). Read for the polling rule and `isDealerOwned`. */
  now: () => Date;
  /** The steps on screen, for the polling rule. Read from a ref, so a new function each render is fine. */
  watch?: WatchSteps | undefined;
}

/** Why the last re-read failed while data is on screen: `forbidden` (403) or `failed` (anything else). */
export type RefreshProblem = "forbidden" | "failed";

/**
 * A dealer's onboarding, for the wizard tabs. Three reads, each under `dealerKey(tenantId)`:
 * - the onboarding (`onboardingKey`): polled while a step on screen (`watch`) is running (every 15 s) or waiting on the provider
 *   (every 60 s), otherwise not. Polling pauses while the browser tab is hidden (TanStack's default) and re-reads on return. A failed
 *   poll keeps the data (`refreshProblem` says so; it does not change from poll to poll, so a page's announcer says it once).
 * - the connections (`connectionsKey`): the "Twilio account" step and the mode. Not polled; refresh after an action that changes them.
 * - the contract limits (`entitlementsKey`, shared with the Contract limits tab): the mode before any connection, and the contract.
 *
 * `isDealerOwned(channel)` is the server's rule (see `onboardingModel.isDealerOwned`), or undefined until both reads it needs are in.
 * `refetch()` re-reads the onboarding only ("Refresh now"). `lastRefreshed` is when the onboarding was last read (0 before).
 */
export function useOnboarding(tenantId: string, { now, watch = watchAll }: UseOnboardingOptions) {
  const watchRef = useRef(watch);
  const nowRef = useRef(now);
  useEffect(() => {
    watchRef.current = watch;
    nowRef.current = now;
  });

  const overview = useQuery({
    queryKey: onboardingKey(tenantId),
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/onboarding", { params: { path: { tenantId } }, signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    // Always stale: returning to the browser tab (or to this dealer tab) re-reads at once, so the page catches up after a pause.
    staleTime: 0,
    refetchInterval: (query) => {
      const data = query.state.data;
      if (data === undefined) return false;
      return pollInterval(watchRef.current(data.tracks, nowRef.current()));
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

  const connectionList = connections.data;
  const entitlementList = entitlements.data;
  const isDealerOwned = useCallback(
    (channel: Channel): boolean | undefined =>
      connectionList === undefined || entitlementList === undefined ? undefined : dealerOwned(channel, connectionList, entitlementList, nowRef.current()),
    [connectionList, entitlementList],
  );
  const { refetch } = overview;
  const refetchOverview = useCallback(() => refetch(), [refetch]);

  let refreshProblem: RefreshProblem | undefined;
  if (overview.isError && overview.data !== undefined) {
    refreshProblem = overview.error instanceof ApiError && overview.error.status === 403 ? "forbidden" : "failed";
  }

  return {
    /** The tracks as last read; undefined until the first read succeeds. */
    tracks: overview.data?.tracks,
    overview,
    connections,
    entitlements,
    isDealerOwned,
    refetch: refetchOverview,
    lastRefreshed: overview.dataUpdatedAt,
    refreshProblem,
  };
}
