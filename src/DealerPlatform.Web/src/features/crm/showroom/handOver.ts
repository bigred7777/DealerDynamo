import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { HandOverRequest, OpenVisits, UpQueueEntry } from "../crmTypes";
import { readAgain } from "../readAgain";
import { READ_AGAIN_LIMIT_MS } from "./showroomTiming";
import { isSavingAt, useSavingAt } from "./storeSaves";
import { withinWriteLimit } from "./writeLimit";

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
/**
 * Told once the open visits, asked for again, have answered or cannot be read. `salespersonName`: who has the visit now, from that list, or
 * from the queue; undefined when neither names them.
 */
export type HandOverOutcome = { kind: "handedOver"; salespersonId: string; salespersonName: string | undefined } | VisitChangeRefusal;

/** Which visit, to whom, and the salesperson the person saw on it (null: none). */
export interface HandOver {
  visitId: string;
  to: NonNullable<HandOverRequest["to"]>;
  expectedSalespersonId: string | null;
}

const isConflict = (error: unknown, slug: string) => error instanceof ApiError && error.status === 409 && error.type === problemType(slug);

/** The key of every call and handover at a store, whichever dialog or list sent it. */
const changeKey = (storeId: string) => [...crmKeys.openVisits(storeId), "change"];

/**
 * What calling and handing over share: none while any save runs at the store, also one of these from before a store switch and back
 * (`waits`), and their refusals.
 */
function useVisitChange(storeId: string) {
  const queryClient = useQueryClient();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const [running, setRunning] = useState(false);
  const openKey = crmKeys.openVisits(storeId);
  const mutationKey = changeKey(storeId);
  const waits = useSavingAt(storeId) || running;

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
    return (await readAgain(queryClient, openKey, READ_AGAIN_LIMIT_MS)) ? undefined : since;
  };

  const refusalOf = async (error: unknown): Promise<VisitChangeRefusal> => {
    if (mayBeAccessChange(error)) {
      void auth.refresh();
      return { kind: "lostAccess" };
    }
    if (isConflict(error, "no-salesperson-available")) {
      await readAgain(queryClient, crmKeys.upQueue(storeId), READ_AGAIN_LIMIT_MS);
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
      if (isSavingAt(queryClient, storeId)) return;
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

  return { queryClient, mutationKey, waits, run, readOpen, readTheRest, readHistory, listed };
}

/**
 * Asks a visit's salesperson to come back to the customer (`callShowroomVisitSalesperson`, `lead.write` at the visit's store). It changes
 * nothing about the visit. That it was sent does not say that they saw it.
 */
export function useCallSalesperson(storeId: string) {
  const { mutationKey, waits, run, readOpen, readHistory, listed } = useVisitChange(storeId);
  const mutation = useAppMutation({
    mutationKey,
    gcTime: 0,
    mutationFn: async (visitId: string, { api }) => {
      const { data, error, response } = await withinWriteLimit((signal) => api.POST("/api/showroom/visits/{id}/call", { params: { path: { id: visitId } }, signal }));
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
        // The answer does not say whom it was about: the visit may have somebody else by now than the person on screen.
        const readSince = await readOpen();
        const holder = readSince === undefined ? listed(visitId)?.salespersonId?.toLowerCase() : undefined;
        const theirs = holder === salespersonId.toLowerCase();
        if (called) return holder === undefined || theirs ? { kind: "called", byAnother: false } : { kind: "changed", readSince };
        if (readSince !== undefined) return { kind: "unclear", readSince };
        return theirs ? { kind: "called", byAnother: true } : { kind: "changed", readSince };
      } finally {
        mutation.reset();
      }
    });
  return { call, waits };
}

/**
 * Hands an open visit to the next person up, who takes the turn, or to the person themselves (`handOverShowroomVisit`, `lead.write` at the
 * visit's store). Done, the open visits, the queue, the days' lists and what the CRM shows of the customer are read again (the opportunity
 * can follow the visit). Nothing is sent again by itself: sent twice, the second answer is that the visit changed.
 */
export function useHandOver(storeId: string) {
  const { queryClient, mutationKey, waits, run, readOpen, readTheRest, readHistory, listed } = useVisitChange(storeId);
  const mutation = useAppMutation({
    mutationKey,
    gcTime: 0,
    mutationFn: async ({ visitId, to, expectedSalespersonId }: HandOver, { api }) => {
      const { data, error, response } = await withinWriteLimit((signal) =>
        api.POST("/api/showroom/visits/{id}/handover", { params: { path: { id: visitId } }, body: { to, expectedSalespersonId }, signal }),
      );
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
        // Whoever was next up may have joined after the queue on screen was read: the list names them.
        await readOpen();
        const theirs = (userId: string | null) => userId?.toLowerCase() === salespersonId.toLowerCase();
        const visit = listed(change.visitId);
        const inQueue = queryClient.getQueryData<UpQueueEntry[]>(crmKeys.upQueue(storeId))?.find((m) => theirs(m.userId));
        const name = (theirs(visit?.salespersonId ?? null) ? visit?.salespersonName?.trim() : undefined) ?? inQueue?.displayName.trim();
        return { kind: "handedOver", salespersonId, salespersonName: name === "" ? undefined : name };
      } finally {
        mutation.reset();
      }
    });
  return { handOver, waits };
}
