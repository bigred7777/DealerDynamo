import { useIsMutating, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { OpenVisits } from "../crmTypes";
import { readAgain } from "./readAgain";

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
 * Ends visits at one store (`endShowroomVisit`, `lead.write` there), one at a time, also across a store switch and back. A visit that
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
      const { data, error, response } = await api.POST("/api/showroom/visits/{id}/depart", { params: { path: { id: visitId } }, body: { outcome } });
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
      await readAgain(queryClient, key);
      return { kind: "alreadyEnded" };
    }
    if (isUnclearOutcome(error)) {
      const since = queryClient.getQueryState(key)?.dataUpdatedAt ?? 0;
      readTheRest(storeId);
      return { kind: "unclear", readSince: (await readAgain(queryClient, key)) ? undefined : since };
    }
    if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && "outcome" in error.fieldErrors) return { kind: "badOutcome" };
    return { kind: "notEnded", line: crmErrorMessage(error) };
  };

  const end = async (visitId: string, outcome: string): Promise<EndVisitOutcome> => {
    let result: EndVisitOutcome = { kind: "ignored" };
    await runOnce(async () => {
      if (queryClient.isMutating({ mutationKey }) > 0) return;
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

  return { end, busy };
}

export type EndVisits = ReturnType<typeof useEndVisit>;
