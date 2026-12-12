import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState } from "react";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useRealtimeEvent } from "../../../app/useRealtime";
import {
  catchUpTake,
  ChatSendError,
  claimedBy,
  maxCatchUpReads,
  mergePage,
  newClientMessageId,
  pageTake,
  sendFailureOf,
  withItem,
  type ChatItem,
  type ConversationPage,
  type RandomFill,
} from "../chatModel";
import type { ConversationSource } from "../chatQueries";
import { useDocumentVisible } from "./onScreen";

/** The send under way or the last one that failed: at most one per conversation. */
export interface SendAttempt {
  clientMessageId: string;
  /** The trimmed text. */
  body: string;
  /** The conversation's newest sequence when it was sent (its stored copy comes after). */
  afterSeq: number;
  state: "sending" | "failed";
  failure?: ChatSendError;
}

/**
 * Reads the newest page, or catches up from the newest message held with `after` (a few reads at most; after a long absence it starts
 * again from the newest page).
 */
async function readConversation(source: ConversationSource, current: ConversationPage | undefined, signal: AbortSignal): Promise<ConversationPage> {
  if (current === undefined || current.items.length === 0) return source.read({ take: pageTake }, signal);
  let merged = current;
  for (let read = 0; read < maxCatchUpReads; read += 1) {
    const page = await source.read({ after: merged.items.at(-1)?.seq ?? 0, take: catchUpTake }, signal);
    merged = mergePage(merged, page, "after");
    if (page.items.length < catchUpTake) return merged;
  }
  return mergePage(undefined, await source.read({ take: pageTake }, signal), "newest");
}

export interface UseConversationOptions {
  /** The newest stored message is on screen (dealership side marks read only then). */
  newestOnScreen: boolean;
  /** For tests: the random source of client message ids. */
  random?: RandomFill | undefined;
}

/**
 * One conversation: the merged-by-sequence cache under `source.key`, kept current by its own nudge, focus and reconnect; earlier
 * messages on request; one send at a time with an optimistic pending item; and, dealership side, the read marker moved when the newest
 * message is on screen and the document is visible (one request in flight, the newest sequence each time, never backwards).
 */
export function useConversation(source: ConversationSource, { newestOnScreen, random }: UseConversationOptions) {
  const queryClient = useQueryClient();
  const { key } = source;

  const query = useQuery({
    queryKey: key,
    queryFn: ({ signal }) => readConversation(source, queryClient.getQueryData<ConversationPage>(key), signal),
    staleTime: 0,
    refetchOnWindowFocus: true,
  });
  const data = query.data;

  const onNudge = (matches: boolean, seq: number) => {
    if (!matches) return;
    const held = queryClient.getQueryData<ConversationPage>(key);
    if (held !== undefined && seq <= held.lastSeq && held.items.some((i) => i.seq === seq)) return;
    void queryClient.invalidateQueries({ queryKey: key, exact: true });
  };
  useRealtimeEvent("message", (nudge) => {
    onNudge(source.live.type === "message" && nudge.threadId.toLowerCase() === source.live.threadId, nudge.seq);
  });
  useRealtimeEvent("support", (nudge) => {
    onNudge(source.live.type === "support" && nudge.tenantId.toLowerCase() === source.live.tenantId, nudge.seq);
  });

  // ------------------------------------------------------------------ earlier messages

  const [earlier, setEarlier] = useState<{ loading: boolean; failed: boolean }>({ loading: false, failed: false });
  const loadEarlier = useCallback(async (): Promise<void> => {
    const held = queryClient.getQueryData<ConversationPage>(key);
    const lowest = held?.items[0]?.seq;
    if (held === undefined || lowest === undefined || !held.hasEarlier) return;
    setEarlier({ loading: true, failed: false });
    try {
      const page = await source.read({ before: lowest, take: pageTake });
      queryClient.setQueryData<ConversationPage>(key, (current) => mergePage(current, page, "before"));
      setEarlier({ loading: false, failed: false });
    } catch {
      setEarlier({ loading: false, failed: true });
    }
  }, [key, queryClient, source]);

  // ------------------------------------------------------------------ sending

  const [attempt, setAttempt] = useState<SendAttempt | undefined>(undefined);
  const [refused, setRefused] = useState(false);
  const sendMutation = useAppMutation({
    mutationFn: ({ clientMessageId, body }: { clientMessageId: string; body: string }, { api }) => source.send(api, clientMessageId, body),
  });
  const { mutateAsync: sendNow } = sendMutation;

  /** Sends `text` (already checked); true once stored. A failed attempt with the same text is sent again under its own client id. */
  const send = useCallback(
    async (text: string): Promise<boolean> => {
      const body = text.trim();
      if (attempt?.state === "sending") return false;
      const clientMessageId = attempt?.state === "failed" && attempt.body === body ? attempt.clientMessageId : newClientMessageId(random);
      const afterSeq = queryClient.getQueryData<ConversationPage>(key)?.lastSeq ?? 0;
      setAttempt({ clientMessageId, body, afterSeq, state: "sending" });
      let stored: ChatItem;
      try {
        stored = await sendNow({ clientMessageId, body });
      } catch (error) {
        if (isSessionEnded(error)) return false;
        const failure = sendFailureOf(error, null);
        setAttempt({ clientMessageId, body, afterSeq, state: "failed", failure });
        if (failure.kind === "cannotReceive") setRefused(true);
        if (failure.kind === "closed") void queryClient.invalidateQueries({ queryKey: key, exact: true });
        return false;
      }
      queryClient.setQueryData<ConversationPage>(key, (current) => withItem(current, stored));
      setAttempt(undefined);
      for (const after of source.afterWrite) void queryClient.invalidateQueries({ queryKey: after });
      return true;
    },
    [attempt, key, queryClient, random, sendNow, source.afterWrite],
  );

  /** The text was changed after a failure: the next send is a new message with a new client id. */
  const dropFailure = useCallback(() => {
    setAttempt((current) => (current?.state === "failed" ? undefined : current));
  }, []);

  // ------------------------------------------------------------------ the read marker (dealership side)

  const visible = useDocumentVisible();
  const markMutation = useAppMutation({
    mutationFn: (seq: number, { api }) => (source.markRead === undefined ? Promise.resolve() : source.markRead(api, seq)),
  });
  /** The newest sequence asked for: never asked for again or below, unless that request failed. */
  const asked = useRef(0);
  /** A request failed while the document was visible: the next one waits until it has been hidden and shown again. */
  const failed = useRef(false);
  const newest = data?.items.at(-1)?.seq ?? 0;
  const read = data?.lastReadSeq ?? 0;
  const { mutate: markNow, isPending: marking } = markMutation;
  const canMark = source.markRead !== undefined && data !== undefined;
  const { afterWrite } = source;
  useEffect(() => {
    if (!visible) {
      failed.current = false;
      return;
    }
    if (!canMark || !newestOnScreen || marking || failed.current || newest <= read || newest <= asked.current) return;
    const previous = asked.current;
    asked.current = newest;
    markNow(newest, {
      onSuccess: () => {
        queryClient.setQueryData<ConversationPage>(key, (current) =>
          current === undefined ? current : { ...current, lastReadSeq: Math.max(current.lastReadSeq ?? 0, newest) },
        );
        for (const after of afterWrite) void queryClient.invalidateQueries({ queryKey: after });
      },
      onError: () => {
        asked.current = previous;
        failed.current = true;
      },
    });
  }, [afterWrite, canMark, key, markNow, marking, newest, newestOnScreen, queryClient, read, visible]);

  const pending = attempt?.state === "sending" && !(data !== undefined && claimedBy(data.items, attempt)) ? attempt : undefined;

  return {
    query,
    data,
    earlier,
    loadEarlier,
    attempt,
    /** The pending message to show at the end of the list, until its stored copy is there. */
    pending,
    send,
    dropFailure,
    /** A send was refused because the colleague can no longer receive messages. */
    refused,
  };
}
