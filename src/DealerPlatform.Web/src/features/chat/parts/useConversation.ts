import { focusManager, useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { newUuid, type RandomFill } from "../../../app/newUuid";
import { useRealtimeEvent } from "../../../app/useRealtime";
import {
  catchUpTake,
  ChatSendError,
  retryable,
  claimedBy,
  contiguousTop,
  maxCatchUpReads,
  mergeFetched,
  mergePage,
  pageTake,
  sendFailureOf,
  withItem,
  type ChatItem,
  type ConversationPage,
  type SendFailureKind,
} from "../chatModel";
import { chatKeys, type ConversationSource } from "../chatQueries";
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
  /** A refusal because the dealer is closed: how many times the conversation had been read by then (a later read may say otherwise). */
  refusedAtRead?: number;
}

/**
 * A failed send kept for its conversation in the query cache, under `chatKeys.unsent`: the person who left before it failed finds it
 * again on return (the text, the same "not sent" line, "Send again" under the same client id). Only failures worth sending again are
 * kept. Being under the chat root, it goes with the cache when the session ends. Held only in memory, never logged.
 */
interface KeptSend {
  clientMessageId: string;
  body: string;
  afterSeq: number;
  kind: SendFailureKind;
  retryAfterSeconds: number | undefined;
}

const keptAttempt = (kept: KeptSend | undefined): SendAttempt | undefined =>
  kept === undefined
    ? undefined
    : { clientMessageId: kept.clientMessageId, body: kept.body, afterSeq: kept.afterSeq, state: "failed", failure: new ChatSendError(kept.kind, kept.retryAfterSeconds) };

/**
 * Reads the newest page, or catches up from the highest sequence held with no gap below it (`contiguousTop`, never simply the last
 * message held, which may be an own send stored past a message not yet seen), a page at a time while pages come back full. After
 * `maxCatchUpReads` full pages it starts again from the newest page (`restart`).
 */
async function readConversation(
  source: ConversationSource,
  current: ConversationPage | undefined,
  signal: AbortSignal,
): Promise<{ page: ConversationPage; restart: boolean }> {
  if (current === undefined || current.items.length === 0) return { page: await source.read({ take: pageTake }, signal), restart: false };
  let merged = current;
  for (let read = 0; read < maxCatchUpReads; read += 1) {
    const page = await source.read({ after: contiguousTop(merged.items), take: catchUpTake }, signal);
    merged = mergePage(merged, page, "after");
    if (page.items.length < catchUpTake) return { page: merged, restart: false };
  }
  return { page: await source.read({ take: pageTake }, signal), restart: true };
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
    // The read starts from the cache as it was, and its result is merged with the cache as it is when it ends: a send answered or
    // earlier messages loaded meanwhile are kept.
    queryFn: async ({ signal }) => {
      const { page, restart } = await readConversation(source, queryClient.getQueryData<ConversationPage>(key), signal);
      return mergeFetched(queryClient.getQueryData<ConversationPage>(key), page, restart);
    },
    staleTime: 0,
    refetchOnWindowFocus: true,
  });
  const data = query.data;

  const onNudge = (matches: boolean, seq: number) => {
    if (!matches) return;
    const held = queryClient.getQueryData<ConversationPage>(key);
    if (held !== undefined && seq <= contiguousTop(held.items)) return;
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
      // Nothing held any more (the cache was cleared: the session ended): the page belongs to nobody and creates no entry. The list no
      // longer starts where this page was asked to end (a fresh start from the newest page came meanwhile): put below it, the page would
      // leave a silent hole, so it is dropped; "Show earlier messages" reaches what lies between.
      queryClient.setQueryData<ConversationPage>(key, (current) =>
        current === undefined || current.items[0]?.seq !== lowest ? current : mergePage(current, page, "before"),
      );
      setEarlier({ loading: false, failed: false });
    } catch {
      setEarlier({ loading: false, failed: true });
    }
  }, [key, queryClient, source]);

  // ------------------------------------------------------------------ sending

  const keptKey = useMemo(() => chatKeys.unsent(key), [key]);
  const [attempt, setAttempt] = useState<SendAttempt | undefined>(() => keptAttempt(queryClient.getQueryData<KeptSend>(keptKey)));
  const keep = useCallback(
    (kept: KeptSend) => {
      // Kept until sent, changed or the session ends: never collected while the person is elsewhere.
      queryClient.setQueryDefaults(chatKeys.unsentRoot, { gcTime: Infinity });
      queryClient.setQueryData<KeptSend>(keptKey, kept);
    },
    [queryClient, keptKey],
  );
  /** Forgets the kept send only if it is the one with `clientMessageId` (another message's success or edit never drops it). */
  const forget = useCallback(
    (clientMessageId: string) => {
      if (queryClient.getQueryData<KeptSend>(keptKey)?.clientMessageId === clientMessageId) {
        queryClient.removeQueries({ queryKey: keptKey, exact: true });
      }
    },
    [queryClient, keptKey],
  );
  // The kept send as the cache holds it now: one may appear while this view is open (a send started on an earlier visit failed after
  // the person came back), and the composer offers it as soon as its box is empty.
  const kept = useSyncExternalStore(
    useCallback((onChange: () => void) => queryClient.getQueryCache().subscribe(onChange), [queryClient]),
    () => queryClient.getQueryData<KeptSend>(keptKey),
  );
  const offered = useMemo(() => keptAttempt(kept), [kept]);
  /** The composer took the kept send into its empty box: it is the failed attempt now ("Send again" uses its client id). */
  const takeOffered = useCallback(() => {
    const now = keptAttempt(queryClient.getQueryData<KeptSend>(keptKey));
    if (now !== undefined) setAttempt((current) => (current?.state === "sending" ? current : now));
  }, [queryClient, keptKey]);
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
      const clientMessageId = attempt?.state === "failed" && attempt.body === body ? attempt.clientMessageId : newUuid(random);
      const afterSeq = queryClient.getQueryData<ConversationPage>(key)?.lastSeq ?? 0;
      setAttempt({ clientMessageId, body, afterSeq, state: "sending" });
      let stored: ChatItem;
      try {
        stored = await sendNow({ clientMessageId, body });
      } catch (error) {
        if (isSessionEnded(error)) return false;
        const failure = sendFailureOf(error, null);
        const reads = queryClient.getQueryState(key)?.dataUpdateCount ?? 0;
        setAttempt({ clientMessageId, body, afterSeq, state: "failed", failure, ...(failure.kind === "closed" ? { refusedAtRead: reads } : {}) });
        // Kept for the conversation even if the person has left it meanwhile (this runs whether or not the page is still there).
        if (retryable.has(failure.kind)) keep({ clientMessageId, body, afterSeq, kind: failure.kind, retryAfterSeconds: failure.retryAfterSeconds });
        else forget(clientMessageId);
        if (failure.kind === "cannotReceive") setRefused(true);
        if (failure.kind === "closed") void queryClient.invalidateQueries({ queryKey: key, exact: true });
        return false;
      }
      const { page, gap } = withItem(queryClient.getQueryData<ConversationPage>(key), stored);
      queryClient.setQueryData<ConversationPage>(key, page);
      setAttempt(undefined);
      forget(clientMessageId);
      // Stored past a message not seen yet (its nudge was lost): catch up to fill the gap.
      if (gap) void queryClient.invalidateQueries({ queryKey: key, exact: true });
      for (const after of source.afterWrite) void queryClient.invalidateQueries({ queryKey: after });
      return true;
    },
    [attempt, forget, key, keep, queryClient, random, sendNow, source.afterWrite],
  );

  // Refused because the dealer was closed, and a read since then says it is open (reopened during the visit): the conversation's word
  // wins, so writing is allowed again (the text stays in the box; the next send is a new message).
  if (
    attempt?.refusedAtRead !== undefined &&
    data?.closed === false &&
    (queryClient.getQueryState(key)?.dataUpdateCount ?? 0) > attempt.refusedAtRead
  ) {
    setAttempt(undefined);
  }

  /** The text was changed after a failure: the next send is a new message with a new client id. */
  const dropFailure = useCallback(() => {
    if (attempt?.state === "failed") forget(attempt.clientMessageId);
    setAttempt((current) => (current?.state === "failed" ? undefined : current));
  }, [attempt, forget]);

  // ------------------------------------------------------------------ the read marker (dealership side)

  const visible = useDocumentVisible();
  const markMutation = useAppMutation({
    mutationFn: (seq: number, { api }) => (source.markRead === undefined ? Promise.resolve() : source.markRead(api, seq)),
    // On the mutation, not on `mutate`: a marker answered after the conversation was left (the person moved on at once) must still
    // move the cached marker and re-read the counts, or the menu keeps counting messages already read. The mutation's options follow
    // the latest render, so `key` and `source` here are this conversation's only because each conversation gets its own hook instance:
    // `ConversationView` is keyed by `source.key`, and `DirectPage` and the staff page remount per id. Keep it so.
    onSuccess: (_answer, seq) => {
      queryClient.setQueryData<ConversationPage>(key, (current) =>
        current === undefined ? current : { ...current, lastReadSeq: Math.max(current.lastReadSeq ?? 0, seq) },
      );
      for (const after of source.afterWrite) void queryClient.invalidateQueries({ queryKey: after });
    },
  });
  /** The newest sequence asked for: never asked for again or below, unless that request failed. */
  const asked = useRef(0);
  /**
   * The newest sequence on screen when a request failed: the next request waits for a newer message on screen, the window regaining
   * focus, or the document being hidden and shown again. Never a timed retry.
   */
  const failedAt = useRef<number | undefined>(undefined);
  const [focusRearms, setFocusRearms] = useState(0);
  useEffect(
    () =>
      focusManager.subscribe((focused) => {
        if (!focused || failedAt.current === undefined) return;
        failedAt.current = undefined;
        setFocusRearms((n) => n + 1);
      }),
    [],
  );
  // Never past a gap: what lies above one has not been shown yet.
  const newest = data === undefined ? 0 : contiguousTop(data.items);
  const read = data?.lastReadSeq ?? 0;
  const { mutate: markNow, isPending: marking } = markMutation;
  const canMark = source.markRead !== undefined && data !== undefined;
  useEffect(() => {
    if (!visible) {
      failedAt.current = undefined;
      return;
    }
    const waitingAfterFailure = failedAt.current !== undefined && newest <= failedAt.current;
    if (!canMark || !newestOnScreen || marking || waitingAfterFailure || newest <= read || newest <= asked.current) return;
    failedAt.current = undefined;
    const previous = asked.current;
    asked.current = newest;
    markNow(newest, {
      onError: () => {
        asked.current = previous;
        failedAt.current = newest;
      },
    });
  }, [canMark, markNow, marking, newest, newestOnScreen, read, visible, focusRearms]);

  const pending = attempt?.state === "sending" && !(data !== undefined && claimedBy(data.items, attempt)) ? attempt : undefined;

  return {
    query,
    data,
    earlier,
    loadEarlier,
    attempt,
    /** A failed send kept for this conversation (see `KeptSend`), to offer when the text box is empty. */
    offered,
    takeOffered,
    /** The pending message to show at the end of the list, until its stored copy is there. */
    pending,
    send,
    dropFailure,
    /** A send was refused because the colleague can no longer receive messages. */
    refused,
  };
}
