import { useQuery, useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useCallback, useEffect, useRef } from "react";
import { readApi, type ApiClient } from "../../api/client";
import { toApiError } from "../../api/problem";
import { chatQueryRoot } from "../../app/realtimeContext";
import { useRealtimeEvent } from "../../app/useRealtime";
import { sendFailureOf, type ChatItem, type ConversationPage, type PageCursor } from "./chatModel";
import type { ChatVoice } from "./chatWords";
import { chatWords } from "./chatWords";

/**
 * Chat's query layer. Every key is under `chatQueryRoot`, which the realtime provider invalidates on each (re)connect, so a nudge missed
 * while disconnected is caught up. Ids in keys are lower-cased. Chat queries keep `refetchOnWindowFocus` on.
 */
export const chatKeys = {
  all: chatQueryRoot,
  summary: [...chatQueryRoot, "summary"] as const,
  colleagues: [...chatQueryRoot, "colleagues"] as const,
  support: [...chatQueryRoot, "support"] as const,
  thread: (threadId: string) => [...chatQueryRoot, "thread", threadId.toLowerCase()] as const,
  staffInbox: [...chatQueryRoot, "staff", "inbox"] as const,
  staffTenant: (tenantId: string) => [...chatQueryRoot, "staff", "tenant", tenantId.toLowerCase()] as const,
  /** Failed sends kept for their conversation (see `useConversation`): never read from the server, cleared with the session's cache. */
  unsentRoot: [...chatQueryRoot, "unsent"] as const,
  /** The failed send kept for the conversation whose key is `conversation`. */
  unsent: (conversation: QueryKey) => [...chatQueryRoot, "unsent", ...conversation.slice(chatQueryRoot.length)] as const,
};

/**
 * One conversation, whoever reads it: the dealership's paths (`/api/chat/threads/{id}`) or the staff's (`/ops/tenants/{id}/chat`). The
 * conversation view only talks to this. Reads go through `readApi`; writes through the `api` that `useAppMutation` hands over.
 */
export interface ConversationSource {
  /** The query key of the conversation, under `chatQueryRoot`. */
  key: QueryKey;
  voice: ChatVoice;
  /** The nudge that says this conversation has a new message. */
  live: { type: "message"; threadId: string } | { type: "support"; tenantId: string };
  read: (cursor: PageCursor, signal?: AbortSignal) => Promise<ConversationPage>;
  /** Sends; a refusal throws `ChatSendError`. */
  send: (api: ApiClient, clientMessageId: string, body: string) => Promise<ChatItem>;
  /** Dealership side only: moves the viewer's read marker to `seq`. */
  markRead?: (api: ApiClient, seq: number) => Promise<void>;
  /** Keys to re-read after a send or a read marker (unread counts, lists). */
  afterWrite: readonly QueryKey[];
  /** False: read only from the start (an inactive colleague). A Closed dealer or a refused send also stops writing. */
  canWrite: boolean;
  /** The line shown in place of the text box when writing is not allowed from the start. */
  closedLine?: string | undefined;
  /** The line shown when there are no messages. */
  emptyLine?: string | undefined;
}

const queryOf = (cursor: PageCursor) => ({
  take: cursor.take,
  ...(cursor.before === undefined ? {} : { before: cursor.before }),
  ...(cursor.after === undefined ? {} : { after: cursor.after }),
});

/** `send`'s refusals as `ChatSendError`, with the answer's `Retry-After`. */
async function sending<T>(request: () => Promise<{ data?: T; error?: unknown; response: Response }>): Promise<T> {
  let answer: { data?: T; error?: unknown; response: Response };
  try {
    answer = await request();
  } catch (error) {
    throw sendFailureOf(error, null);
  }
  const { data, error, response } = answer;
  if (data === undefined || !response.ok) throw sendFailureOf(toApiError(response, error), response.headers.get("Retry-After"));
  return data;
}

export interface DealerThreadOptions {
  canWrite?: boolean;
  closedLine?: string;
  emptyLine?: string;
}

/**
 * A dealership user's conversation by thread id. The viewer's own messages read "You"; every other sender is the server's `sender`
 * exactly as sent, so staff are exactly "DealerDynamo support" and no staff identity can appear.
 */
export function dealerThreadSource(threadId: string, options: DealerThreadOptions = {}): ConversationSource {
  const id = threadId.toLowerCase();
  const path = { threadId: id };
  const item = (m: { seq: number; sender: string; mine: boolean; body: string; sentAt: string }): ChatItem => ({
    seq: m.seq,
    sender: m.mine ? chatWords.you : m.sender,
    mine: m.mine,
    ours: m.mine,
    body: m.body,
    sentAt: m.sentAt,
  });
  return {
    key: chatKeys.thread(id),
    voice: "dealer",
    live: { type: "message", threadId: id },
    read: async (cursor, signal) => {
      const { data, error, response } = await readApi.GET("/api/chat/threads/{threadId}/messages", {
        params: { path, query: queryOf(cursor) },
        ...(signal === undefined ? {} : { signal }),
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return { items: data.items.map(item), hasEarlier: data.hasEarlier, lastSeq: data.lastSeq, lastReadSeq: data.lastReadSeq, closed: false };
    },
    send: async (api, clientMessageId, body) =>
      item(await sending(() => api.POST("/api/chat/threads/{threadId}/messages", { params: { path }, body: { clientMessageId, body } }))),
    markRead: async (api, seq) => {
      const { error, response } = await api.PUT("/api/chat/threads/{threadId}/read", { params: { path }, body: { seq } });
      if (!response.ok) throw toApiError(response, error);
    },
    afterWrite: [chatKeys.summary, chatKeys.colleagues],
    canWrite: options.canWrite ?? true,
    closedLine: options.closedLine,
    emptyLine: options.emptyLine,
  };
}

/**
 * A dealership's support conversation as staff read it. Their own messages read "You"; other staff their sign-in address (or
 * "DealerDynamo staff" for a removed account), dealership users their name, all as the server sends them. Reading marks nothing.
 */
export function staffSupportSource(tenantId: string): ConversationSource {
  const id = tenantId.toLowerCase();
  const path = { tenantId: id };
  const item = (m: { seq: number; senderKind: "User" | "Staff"; sender: string; mine: boolean; body: string; sentAt: string }): ChatItem => ({
    seq: m.seq,
    sender: m.senderKind === "Staff" && m.mine ? chatWords.you : m.sender,
    mine: m.mine,
    ours: m.senderKind === "Staff",
    body: m.body,
    sentAt: m.sentAt,
  });
  return {
    key: chatKeys.staffTenant(id),
    voice: "staff",
    live: { type: "support", tenantId: id },
    read: async (cursor, signal) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/chat/messages", {
        params: { path, query: queryOf(cursor) },
        ...(signal === undefined ? {} : { signal }),
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return { items: data.items.map(item), hasEarlier: data.hasEarlier, lastSeq: data.lastSeq, closed: data.closed };
    },
    send: async (api, clientMessageId, body) =>
      item(await sending(() => api.POST("/ops/tenants/{tenantId}/chat/messages", { params: { path }, body: { clientMessageId, body } }))),
    afterWrite: [chatKeys.staffInbox],
    canWrite: true,
  };
}

/** Runs `run` every `ms` milliseconds; returns a function that stops it. Tests pass their own. */
export type Every = (ms: number, run: () => void) => () => void;

export const systemEvery: Every = (ms, run) => {
  const id = setInterval(run, ms);
  return () => {
    clearInterval(id);
  };
};

/** Unread totals for the menus: `GET /api/chat/summary` (support null without `chat.support`). */
export function useChatSummary() {
  return useQuery({
    queryKey: chatKeys.summary,
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/chat/summary", { signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 15_000,
    refetchOnWindowFocus: true,
  });
}

/** How often the unread summary and the staff inbox re-read while the page is visible: a lost nudge costs at most this long. */
export const countsEveryMs = 60_000;

/**
 * Reads `key` again every `countsEveryMs` while the document is visible (never in a hidden tab), for a count a nudge keeps current:
 * a nudge that was lost, or a group the connection did not join, then costs at most a minute. Mounted once per shell.
 */
export function useReReadEvery(key: QueryKey, every: Every): void {
  const queryClient = useQueryClient();
  useEffect(
    () =>
      every(countsEveryMs, () => {
        if (document.visibilityState !== "visible") return;
        void queryClient.invalidateQueries({ queryKey: key, exact: true }, { cancelRefetch: false });
      }),
    [every, key, queryClient],
  );
}

/** How often an open colleague list re-reads (a status that expires is not pushed). */
export const colleaguesEveryMs = 60_000;

/** The dealership's colleagues as the server orders them (by name): order them with `orderColleagues`. Re-read every minute while shown. */
export function useColleagues({ every = systemEvery }: { every?: Every } = {}) {
  const queryClient = useQueryClient();
  useEffect(
    () =>
      every(colleaguesEveryMs, () => {
        void queryClient.invalidateQueries({ queryKey: chatKeys.colleagues });
      }),
    [every, queryClient],
  );
  return useQuery({
    queryKey: chatKeys.colleagues,
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/api/chat/colleagues", { signal });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    staleTime: 15_000,
    refetchOnWindowFocus: true,
  });
}

/**
 * Reads `key` again for a nudge without wasting reads on a burst: when no read of it is under way, one starts (stale data shown
 * meanwhile); when one is, it is left to finish (never cancelled and restarted) and exactly one more read follows it, so the last change is
 * not missed. A follow-up still waiting when the caller unmounts is dropped.
 */
function useReadAgain(): (key: QueryKey) => void {
  const queryClient = useQueryClient();
  const waiting = useRef(new Map<string, () => void>());
  useEffect(() => {
    const pending = waiting.current;
    return () => {
      for (const stop of pending.values()) stop();
      pending.clear();
    };
  }, []);
  return useCallback(
    (key: QueryKey) => {
      const query = queryClient.getQueryCache().find({ queryKey: key, exact: true });
      if (query?.state.fetchStatus !== "fetching") {
        void queryClient.invalidateQueries({ queryKey: key, exact: true }, { cancelRefetch: false });
        return;
      }
      const hash = query.queryHash;
      if (waiting.current.has(hash)) return;
      const stop = queryClient.getQueryCache().subscribe((event) => {
        if (event.query.queryHash !== hash || event.query.state.fetchStatus === "fetching") return;
        stop();
        waiting.current.delete(hash);
        void queryClient.invalidateQueries({ queryKey: key, exact: true }, { cancelRefetch: false });
      });
      waiting.current.set(hash, stop);
    },
    [queryClient],
  );
}

/**
 * Keeps counts and lists current from the nudges, for the shells: dealership side, any `message` re-reads the unread summary and the
 * colleague list (a `presence` the colleague list); staff side, any `support` re-reads the inbox. A burst of nudges costs at most one read
 * more than the one under way (`useReadAgain`). The conversation on screen follows its own nudges (`useConversation`).
 */
export function useChatCountsLive(): void {
  const readAgain = useReadAgain();
  useRealtimeEvent("message", () => {
    readAgain(chatKeys.summary);
    readAgain(chatKeys.colleagues);
  });
  useRealtimeEvent("presence", () => {
    readAgain(chatKeys.colleagues);
  });
  useRealtimeEvent("support", () => {
    readAgain(chatKeys.staffInbox);
  });
}
