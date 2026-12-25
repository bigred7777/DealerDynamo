import { useIsMutating, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError, problemType, toApiError, type OpenVisitRef } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { BoardVisit, OpenVisits, StartVisitRequest, StartVisitResponse } from "../crmTypes";
import { readAgain } from "../readAgain";
import { READ_AGAIN_LIMIT_MS } from "./showroomTiming";
import { isSavingAt, useSavingAt } from "./storeSaves";
import { withinWriteLimit } from "./writeLimit";

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** How ending a visit went. `ignored`: another one was running, or the session ended; nothing is said. */
export type EndVisitOutcome =
  | { kind: "saved" | "ignored" }
  /** It had ended already: nothing of this one was saved. */
  | { kind: "alreadyEnded" }
  /** Nobody can say whether it was saved. `readSince`: the open visits were not read again; the time of the read on screen. */
  | { kind: "unclear"; readSince: number | undefined }
  /** The person may no longer do this here. */
  | { kind: "lostAccess" }
  /** The server refused the outcome's text. */
  | { kind: "badOutcome" }
  | { kind: "notEnded"; line: string };

/**
 * Ends visits at one store (`endShowroomVisit`, `lead.write` there), one at a time, also across a store switch and back (`busy`), and
 * not while any other save runs at the store (`waits`). A visit that
 * ended leaves the open visits on screen at once; then the open visits, every day's list and the up queue (its salesperson may be free
 * again) are read again, for the store it was sent for. A refusal because it had ended, and an unclear outcome, read them again too.
 * Nothing is sent again by itself. A 403 or 404 reads `/api/me` again: no visit is ever deleted, so a 404 means the right to it went.
 */
export function useEndVisit(storeId: string) {
  const queryClient = useQueryClient();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const [running, setRunning] = useState(false);
  const mutationKey = [...crmKeys.openVisits(storeId), "end"];
  const busy = useIsMutating({ mutationKey }) > 0 || running;
  const waits = useSavingAt(storeId) || running;

  /** Reads the store's days and queue again, without waiting for them. */
  const readTheRest = (store: string) => {
    void queryClient.invalidateQueries({ queryKey: crmKeys.showroomBoards(store) });
    void queryClient.invalidateQueries({ queryKey: crmKeys.upQueue(store) });
  };

  const mutation = useAppMutation({
    mutationKey,
    gcTime: 0,
    mutationFn: async ({ store, visitId, outcome }: { store: string; visitId: string; outcome: string }, { api }) => {
      // A read already on its way would put the visit back.
      await queryClient.cancelQueries({ queryKey: crmKeys.openVisits(store) });
      const { data, error, response } = await withinWriteLimit((signal) => api.POST("/api/showroom/visits/{id}/depart", { params: { path: { id: visitId } }, body: { outcome }, signal }));
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: async (_answer, { store, visitId }) => {
      const key = crmKeys.openVisits(store);
      await queryClient.cancelQueries({ queryKey: key });
      queryClient.setQueryData<OpenVisits>(key, (current) => current && { ...current, visits: current.visits.filter((v) => !same(v.id, visitId)) });
      void queryClient.invalidateQueries({ queryKey: key });
      readTheRest(store);
    },
  });

  const refusalOf = async (error: unknown): Promise<EndVisitOutcome> => {
    const key = crmKeys.openVisits(storeId);
    if (mayBeAccessChange(error)) {
      void auth.refresh();
      return { kind: "lostAccess" };
    }
    if (error instanceof ApiError && error.status === 409 && error.type === problemType("visit-already-ended")) {
      readTheRest(storeId);
      await readAgain(queryClient, key, READ_AGAIN_LIMIT_MS);
      return { kind: "alreadyEnded" };
    }
    if (isUnclearOutcome(error)) {
      const since = queryClient.getQueryState(key)?.dataUpdatedAt ?? 0;
      readTheRest(storeId);
      return { kind: "unclear", readSince: (await readAgain(queryClient, key, READ_AGAIN_LIMIT_MS)) ? undefined : since };
    }
    if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && "outcome" in error.fieldErrors) return { kind: "badOutcome" };
    return { kind: "notEnded", line: crmErrorMessage(error) };
  };

  const end = async (visitId: string, outcome: string): Promise<EndVisitOutcome> => {
    let result: EndVisitOutcome = { kind: "ignored" };
    await runOnce(async () => {
      if (isSavingAt(queryClient, storeId)) return;
      setRunning(true);
      try {
        await mutation.mutateAsync({ store: storeId, visitId, outcome });
        result = { kind: "saved" };
      } catch (error) {
        if (!isSessionEnded(error)) result = await refusalOf(error);
      } finally {
        mutation.reset();
        setRunning(false);
      }
    });
    return result;
  };

  return { end, busy, waits };
}

export type EndVisits = ReturnType<typeof useEndVisit>;

/** How logging a walk-in went. `ignored`: another one was running, or the session ended; nothing is said. */
export type StartVisitOutcome =
  /**
   * `visit` as the list read after it shows it (undefined: the list could not be read). Also a retry that found its first try's visit;
   * `endedSince`: that one has ended by now, as the whole list lacks it, so nobody is in the showroom because of it.
   */
  | { kind: "saved"; answer: StartVisitResponse; visit: BoardVisit | undefined; endedSince: boolean }
  | { kind: "ignored" }
  /**
   * The customer has been in the showroom since earlier today; the open visits were asked for again. `listReadAt`: when the list on screen
   * at the refusal had been read, so that only a later one can say that the visit has ended.
   */
  | { kind: "alreadyHere"; openVisit: OpenVisitRef; listReadAt: number }
  /** Nobody was named and nobody can take the customer; the queue was asked for again. */
  | { kind: "nobodyAvailable" }
  /** The retry key was refused: another try needs a new one. */
  | { kind: "keyRefused" }
  /** Nobody can say whether it was logged. `readSince`: the open visits were not read again; the time of the read on screen. */
  | { kind: "unclear"; readSince: number | undefined }
  /** The person may no longer do this here. */
  | { kind: "lostAccess" }
  /** The server refused these fields (its keys). */
  | { kind: "badFields"; errors: Record<string, string[]> }
  | { kind: "notLogged"; line: string };

/**
 * Logs walk-ins at one store (`startShowroomVisit`, `lead.write` there), one at a time, also across a store switch and back (`busy`),
 * and not while any other save runs at the store (`waits`). Once logged,
 * the open visits are read again, for the store it was sent for, before it says so; the up queue, the days' lists and what the CRM shows
 * of the customer are marked to be read again. Nothing is sent again by itself. After an unclear outcome the same request with the same
 * `clientKey` may be sent again: the server answers the first try's visit when there is one (CRM return visits design 4.1).
 */
export function useStartVisit(storeId: string) {
  const queryClient = useQueryClient();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const [running, setRunning] = useState(false);
  const mutationKey = [...crmKeys.openVisits(storeId), "start"];
  const busy = useIsMutating({ mutationKey }) > 0 || running;
  const waits = useSavingAt(storeId) || running;
  const openKey = crmKeys.openVisits(storeId);

  const readTheRest = () => {
    void queryClient.invalidateQueries({ queryKey: crmKeys.showroomBoards(storeId) });
    void queryClient.invalidateQueries({ queryKey: crmKeys.upQueue(storeId) });
  };

  const mutation = useAppMutation({
    mutationKey,
    gcTime: 0,
    mutationFn: async (body: StartVisitRequest, { api }) => {
      const { data, error, response } = await withinWriteLimit((signal) => api.POST("/api/showroom/visits", { body, signal }));
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: ({ customerId, customerCreated }) => {
      readTheRest();
      // The visit joined or opened an opportunity (which can move its lead), is in the history, and may have given them a new number.
      const stale = [crmKeys.customer(customerId), crmKeys.timeline(customerId), crmKeys.opportunityRecords(), crmKeys.leadRecords()];
      for (const queryKey of customerCreated ? [...stale, crmKeys.customerLists()] : stale) void queryClient.invalidateQueries({ queryKey });
    },
  });

  const refusalOf = async (error: unknown): Promise<StartVisitOutcome> => {
    if (mayBeAccessChange(error)) {
      void auth.refresh();
      return { kind: "lostAccess" };
    }
    if (error instanceof ApiError && error.status === 409 && error.type === problemType("no-salesperson-available")) {
      await readAgain(queryClient, crmKeys.upQueue(storeId), READ_AGAIN_LIMIT_MS);
      return { kind: "nobodyAvailable" };
    }
    if (error instanceof ApiError && error.openVisit !== undefined) {
      const listReadAt = queryClient.getQueryState(openKey)?.dataUpdatedAt ?? 0;
      readTheRest();
      await readAgain(queryClient, openKey, READ_AGAIN_LIMIT_MS);
      return { kind: "alreadyHere", openVisit: error.openVisit, listReadAt };
    }
    if (error instanceof ApiError && error.status === 409 && error.type === problemType("conflict")) return { kind: "keyRefused" };
    if (isUnclearOutcome(error)) {
      const since = queryClient.getQueryState(openKey)?.dataUpdatedAt ?? 0;
      readTheRest();
      return { kind: "unclear", readSince: (await readAgain(queryClient, openKey, READ_AGAIN_LIMIT_MS)) ? undefined : since };
    }
    if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
      if ("salespersonId" in error.fieldErrors) {
        void queryClient.invalidateQueries({ queryKey: crmKeys.people(storeId) });
        void queryClient.invalidateQueries({ queryKey: crmKeys.upQueue(storeId) });
      }
      return { kind: "badFields", errors: error.fieldErrors };
    }
    return { kind: "notLogged", line: crmErrorMessage(error) };
  };

  const start = async (body: StartVisitRequest): Promise<StartVisitOutcome> => {
    let result: StartVisitOutcome = { kind: "ignored" };
    await runOnce(async () => {
      if (isSavingAt(queryClient, storeId)) return;
      setRunning(true);
      try {
        const answer = await mutation.mutateAsync(body);
        const list = (await readAgain(queryClient, openKey, READ_AGAIN_LIMIT_MS)) ? queryClient.getQueryData<OpenVisits>(openKey) : undefined;
        const visit = list?.visits.find((v) => same(v.id, answer.visitId));
        result = { kind: "saved", answer, visit, endedSince: answer.replayed && visit === undefined && list?.more === false };
      } catch (error) {
        if (!isSessionEnded(error)) result = await refusalOf(error);
      } finally {
        mutation.reset();
        setRunning(false);
      }
    });
    return result;
  };

  return { start, busy, waits };
}
