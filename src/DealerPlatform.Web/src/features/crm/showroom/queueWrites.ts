import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { ApiClient } from "../../../api/client";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { UpQueueEntry } from "../crmTypes";
import { crmWords } from "../crmWords";
import { isNamesOutage } from "./showroomQueries";
import { showroomWords } from "./showroomWords";

/** A change to the up queue: one's own place, or a manager's change to someone else's. A move names the neighbour the screen showed. */
export type QueueChange =
  | { kind: "join" | "leave" | "away" | "back" }
  | { kind: "move"; userId: string; direction: "up" | "down"; passingUserId: string }
  | { kind: "remove"; userId: string };

/** How a change ended. `ignored`: another one was running, or the session ended; nothing is said. */
export type QueueOutcome =
  | { kind: "saved"; queue: UpQueueEntry[] }
  | {
      kind: "refused";
      title: string;
      line?: string | undefined;
      /** The queue as last read, for whether someone is still in it. */
      queue: UpQueueEntry[] | undefined;
      /** The queue should have been read again and could not be: what is said holds only until it is. */
      notRead?: boolean | undefined;
      /** The person may no longer do this here. */
      lostAccess?: boolean | undefined;
    }
  | { kind: "ignored" };

/** Sends `change`; the answer is the whole queue. */
async function send(api: ApiClient, storeId: string, change: QueueChange): Promise<UpQueueEntry[]> {
  const params = { path: { rooftop: storeId } };
  const answer = () => {
    switch (change.kind) {
      case "join":
        return api.POST("/api/showroom/{rooftop}/up-queue/join", { params });
      case "leave":
        return api.POST("/api/showroom/{rooftop}/up-queue/leave", { params });
      case "away":
        return api.POST("/api/showroom/{rooftop}/up-queue/away", { params });
      case "back":
        return api.POST("/api/showroom/{rooftop}/up-queue/back", { params });
      case "move": {
        const { userId, direction, passingUserId } = change;
        return api.POST("/api/showroom/{rooftop}/up-queue/move", { params, body: { userId, direction, passingUserId } });
      }
      case "remove":
        return api.DELETE("/api/showroom/{rooftop}/up-queue/{userId}", { params: { path: { rooftop: storeId, userId: change.userId } } });
    }
  };
  const { data, error, response } = await answer();
  if (data === undefined || !response.ok) throw toApiError(response, error);
  return data;
}

/**
 * Changes to one store's up queue, one at a time (`running` says which; a second is ignored). The answer replaces the queue on screen; a
 * read already on its way is cancelled before the change is sent and again before its answer is kept, so an older queue never lands on
 * top. A refusal because the queue moved meanwhile (every 409 `conflict`; 404 on a move or a removal) reads the queue again and says so;
 * nothing is sent again by itself. An unclear outcome reads it again too. A 403 or 404 also reads `/api/me` again: a 404 may mean the
 * permission went at this store only, and on one's own place it can mean nothing else.
 */
export function useQueueChange(storeId: string) {
  const queryClient = useQueryClient();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const [running, setRunning] = useState<QueueChange | undefined>(undefined);
  const mutation = useAppMutation({
    gcTime: 0,
    mutationFn: async ({ store, change }: { store: string; change: QueueChange }, { api }) => {
      await queryClient.cancelQueries({ queryKey: crmKeys.upQueue(store) });
      return send(api, store, change);
    },
    // Keyed by the store it was sent for, whatever is on screen by now.
    onSuccess: async (queue, { store }) => {
      await queryClient.cancelQueries({ queryKey: crmKeys.upQueue(store) });
      queryClient.setQueryData(crmKeys.upQueue(store), queue);
    },
  });

  const refusalOf = async (error: unknown, change: QueueChange): Promise<QueueOutcome> => {
    const words = showroomWords.refused;
    const key = crmKeys.upQueue(storeId);
    const queue = () => queryClient.getQueryData<UpQueueEntry[]>(key);
    /** Whether the queue on screen was read again. */
    const readAgain = async () => {
      try {
        await queryClient.invalidateQueries({ queryKey: key }, { throwOnError: true });
        return true;
      } catch {
        return false;
      }
    };
    if (mayBeAccessChange(error)) void auth.refresh();
    const onSomeone = change.kind === "move" || change.kind === "remove";
    const status = error instanceof ApiError ? error.status : undefined;
    if ((error instanceof ApiError && status === 409 && error.type === problemType("conflict")) || (status === 404 && onSomeone)) {
      const read = await readAgain();
      return { kind: "refused", title: read ? words.changed : words.changedNotRead, queue: queue(), notRead: !read };
    }
    if (status === 403 || status === 404) return { kind: "refused", title: crmWords.problems.forbidden, queue: queue(), lostAccess: true };
    if (isUnclearOutcome(error)) {
      const read = await readAgain();
      return { kind: "refused", title: words.unclear, line: read ? words.unclearNext : words.unclearNotRead, queue: queue(), notRead: !read };
    }
    return { kind: "refused", title: words.notChanged, line: isNamesOutage(error) ? words.names : crmErrorMessage(error), queue: queue() };
  };

  const run = async (change: QueueChange): Promise<QueueOutcome> => {
    let outcome: QueueOutcome = { kind: "ignored" };
    await runOnce(async () => {
      setRunning(change);
      try {
        outcome = { kind: "saved", queue: await mutation.mutateAsync({ store: storeId, change }) };
      } catch (error) {
        if (!isSessionEnded(error)) outcome = await refusalOf(error, change);
      } finally {
        mutation.reset();
        setRunning(undefined);
      }
    });
    return outcome;
  };

  return { run, running };
}

export type QueueChanges = ReturnType<typeof useQueueChange>;
