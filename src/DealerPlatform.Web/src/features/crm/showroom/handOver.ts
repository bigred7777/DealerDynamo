import { useIsMutating, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { HandOverRequest, OpenVisits } from "../crmTypes";
import { readAgain } from "../readAgain";

/** Why a call or a handover did not go through. `ignored`: another one was running, or the session ended; nothing is said. */
export type VisitChangeRefusal =
  | { kind: "ignored" }
  /** The visit has ended, or has another salesperson than the one on screen. `readSince`: as in `unclear`. */
  | { kind: "changed"; readSince: number | undefined }
  /** Nobody can say whether it was done. `readSince`: the open visits were not read again; the time of the read on screen. */
  | { kind: "unclear"; readSince: number | undefined }
  /** Nobody else can take the customer; the queue was asked for again. */
  | { kind: "nobodyAvailable" }
  /** The person cannot take customers at this store. */
  | { kind: "cannotTake" }
  /** The person may no longer do this here. */
  | { kind: "lostAccess" }
  | { kind: "notDone"; line: string };

/** `byAnother`: nothing was sent, because they had been told less than a minute before. */
export type CallOutcome = { kind: "called"; byAnother: boolean } | VisitChangeRefusal;
/** `read`: settles once the open visits, asked for again, have answered or cannot be read. */
export type HandOverOutcome = { kind: "handedOver"; salespersonId: string; read: Promise<unknown> } | VisitChangeRefusal;

/** Which visit, to whom, and the salesperson the person saw on it (null: none). */
export interface HandOver {
  visitId: string;
  to: NonNullable<HandOverRequest["to"]>;
  expectedSalespersonId: string | null;
}

const isConflict = (error: unknown, slug: string) => error instanceof ApiError && error.status === 409 && error.type === problemType(slug);

/** The key of every call and handover at a store, whichever dialog or list sent it. */
const changeKey = (storeId: string) => [...crmKeys.openVisits(storeId), "change"];

/** Whether a call or a handover at the store is under way, also one from before the person went elsewhere and came back. */
export function useVisitChanging(storeId: string): boolean {
  return useIsMutating({ mutationKey: changeKey(storeId) }) > 0;
}

/** What calling and handing over share: one of either at a time for each store, also across a store switch and back, and their refusals. */
function useVisitChange(storeId: string) {
  const queryClient = useQueryClient();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const [running, setRunning] = useState(false);
  const openKey = crmKeys.openVisits(storeId);
  const mutationKey = changeKey(storeId);
  const busy = useIsMutating({ mutationKey }) > 0 || running;

  const readTheRest = () => {
    void queryClient.invalidateQueries({ queryKey: crmKeys.showroomBoards(storeId) });
    void queryClient.invalidateQueries({ queryKey: crmKeys.upQueue(storeId) });
  };
  const listed = (visitId: string) => queryClient.getQueryData<OpenVisits>(openKey)?.visits.find((v) => v.id.toLowerCase() === visitId.toLowerCase());
  /** The server leaves a note in the customer's history. */
  const readHistory = (customerId: string | undefined) => {
    if (customerId !== undefined) void queryClient.invalidateQueries({ queryKey: crmKeys.timeline(customerId) });
  };

  /** Reads the open visits now; undefined when an answer came, else the time of the read on screen. */
  const readOpen = async (): Promise<number | undefined> => {
    const since = queryClient.getQueryState(openKey)?.dataUpdatedAt ?? 0;
    return (await readAgain(queryClient, openKey)) ? undefined : since;
  };

  const refusalOf = async (error: unknown): Promise<VisitChangeRefusal> => {
    if (mayBeAccessChange(error)) {
      void auth.refresh();
      return { kind: "lostAccess" };
    }
    if (isConflict(error, "no-salesperson-available")) {
      await readAgain(queryClient, crmKeys.upQueue(storeId));
      return { kind: "nobodyAvailable" };
    }
    if (isConflict(error, "conflict") || isConflict(error, "visit-already-ended")) {
      readTheRest();
      return { kind: "changed", readSince: await readOpen() };
    }
    if (isUnclearOutcome(error)) {
      readTheRest();
      return { kind: "unclear", readSince: await readOpen() };
    }
    if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && "to" in error.fieldErrors) {
      // Their role changed a moment ago: who can take customers is in both.
      void auth.refresh();
      void queryClient.invalidateQueries({ queryKey: crmKeys.upQueue(storeId) });
      return { kind: "cannotTake" };
    }
    return { kind: "notDone", line: crmErrorMessage(error) };
  };

  /** Runs `write` unless another one is running; its error as a refusal. */
  const run = async <T,>(write: () => Promise<T>): Promise<T | VisitChangeRefusal> => {
    let outcome: T | VisitChangeRefusal = { kind: "ignored" };
    await runOnce(async () => {
      if (queryClient.isMutating({ mutationKey }) > 0) return;
      setRunning(true);
      try {
        outcome = await write();
      } catch (error) {
        if (!isSessionEnded(error)) outcome = await refusalOf(error);
      } finally {
        setRunning(false);
      }
    });
    return outcome;
  };

  return { queryClient, mutationKey, busy, run, readOpen, readTheRest, readHistory, listed };
}

/**
 * Asks a visit's salesperson to come back to the customer (`callShowroomVisitSalesperson`, `lead.write` at the visit's store). It changes
 * nothing about the visit. That it was sent does not say that they saw it.
 */
export function useCallSalesperson(storeId: string) {
  const { mutationKey, busy, run, readOpen, readHistory, listed } = useVisitChange(storeId);
  const mutation = useAppMutation({
    mutationKey,
    gcTime: 0,
    mutationFn: async (visitId: string, { api }) => {
      const { data, error, response } = await api.POST("/api/showroom/visits/{id}/call", { params: { path: { id: visitId } } });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: (_answer, visitId) => {
      readHistory(listed(visitId)?.customerId);
    },
  });

  /** `salespersonId`: whom the person saw on the visit. */
  const call = (visitId: string, salespersonId: string): Promise<CallOutcome> =>
    run<CallOutcome>(async () => {
      try {
        const { called } = await mutation.mutateAsync(visitId);
        if (called) return { kind: "called", byAnother: false };
        // Why it was not sent is not in the answer: the visit may have somebody else by now, whom nobody told.
        const readSince = await readOpen();
        if (readSince !== undefined) return { kind: "unclear", readSince };
        const theirs = listed(visitId)?.salespersonId?.toLowerCase() === salespersonId.toLowerCase();
        return theirs ? { kind: "called", byAnother: true } : { kind: "changed", readSince };
      } finally {
        mutation.reset();
      }
    });
  return { call, busy };
}

/**
 * Hands an open visit to the next person up, who takes the turn, or to the person themselves (`handOverShowroomVisit`, `lead.write` at the
 * visit's store). Done, the open visits, the queue, the days' lists and what the CRM shows of the customer are read again (the opportunity
 * can follow the visit). Nothing is sent again by itself: sent twice, the second answer is that the visit changed.
 */
export function useHandOver(storeId: string) {
  const { queryClient, mutationKey, busy, run, readOpen, readTheRest, readHistory, listed } = useVisitChange(storeId);
  const mutation = useAppMutation({
    mutationKey,
    gcTime: 0,
    mutationFn: async ({ visitId, to, expectedSalespersonId }: HandOver, { api }) => {
      const { data, error, response } = await api.POST("/api/showroom/visits/{id}/handover", { params: { path: { id: visitId } }, body: { to, expectedSalespersonId } });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: (_answer, { visitId }) => {
      const customerId = listed(visitId)?.customerId;
      readTheRest();
      readHistory(customerId);
      // Whoever has the visit now has not been told by anybody, even if they had it before.
      queryClient.removeQueries({ queryKey: crmKeys.visitCalls(visitId) });
      for (const queryKey of [crmKeys.opportunityRecords(), ...(customerId === undefined ? [] : [crmKeys.customer(customerId)])]) void queryClient.invalidateQueries({ queryKey });
    },
  });

  const handOver = (change: HandOver): Promise<HandOverOutcome> =>
    run<HandOverOutcome>(async () => {
      try {
        const { salespersonId } = await mutation.mutateAsync(change);
        return { kind: "handedOver", salespersonId, read: readOpen() };
      } finally {
        mutation.reset();
      }
    });
  return { handOver, busy };
}
