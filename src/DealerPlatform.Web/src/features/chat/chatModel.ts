import { ApiError, NetworkError, problemType, reasonCodeOf } from "../../api/problem";
import type { components } from "../../api/schema";
import { formatDate, formatTimeOfDay } from "../../app/dates";

/**
 * Chat's pure rules, shared by the dealership area and the staff pages: the common page shape both adapters produce, how pages merge,
 * how a pending send is matched to its stored copy, day groups and time labels, colleague order, client message ids, the body rules
 * the server applies, how a refused send is sorted, and where the message list scrolls. No clock is read here: callers pass `now`.
 */

export type ChatStatus = "Online" | "Away" | "Offline";
export type ChatColleague = components["schemas"]["ChatColleagueView"];

/** One stored message, as the conversation view shows it. */
export interface ChatItem {
  seq: number;
  /** The label to show: "You" for the viewer's own, otherwise the server's `sender` exactly as sent. */
  sender: string;
  /** The viewer's own message (the server's `mine`). */
  mine: boolean;
  /** Shown on "our" side: dealership side, the viewer's own; staff side, any staff message. */
  ours: boolean;
  body: string;
  sentAt: string;
}

/** A conversation as held in the query cache: every loaded message, unique by sequence, ascending. */
export interface ConversationPage {
  items: ChatItem[];
  /** A message exists below the lowest item. */
  hasEarlier: boolean;
  /** The thread's newest sequence as last read. */
  lastSeq: number;
  /** The viewer's read marker (dealership side only). */
  lastReadSeq?: number | undefined;
  /** The conversation is read only (staff side: a Closed dealer). */
  closed: boolean;
}

/** A page request: newest `take`, below `before`, or above `after`. */
export interface PageCursor {
  before?: number;
  after?: number;
  take: number;
}

/** The first read and each "Show earlier messages". */
export const pageTake = 50;
/** Each catch-up read (the server's maximum). */
export const catchUpTake = 100;
/** Catch-up reads before giving up and starting again from the newest page. */
export const maxCatchUpReads = 3;
/** `ChatService.MaxBodyLength`. */
export const maxBodyLength = 4000;
/** The character count shows from here. */
export const countFrom = 3500;

const maxSeqOf = (items: readonly ChatItem[]) => items.at(-1)?.seq ?? 0;

/**
 * `next` merged into `current`: `newest` replaces (a fresh start), `after` appends a catch-up, `before` prepends earlier messages.
 * Items stay unique by sequence (messages never change, so a duplicate is the same message); the read marker never moves back; earlier
 * messages keep `closed` as it was.
 */
export function mergePage(current: ConversationPage | undefined, next: ConversationPage, direction: "newest" | "after" | "before"): ConversationPage {
  if (current === undefined || direction === "newest") return { ...next, items: [...next.items].sort((a, b) => a.seq - b.seq) };
  const bySeq = new Map<number, ChatItem>();
  for (const i of current.items) bySeq.set(i.seq, i);
  for (const i of next.items) bySeq.set(i.seq, i);
  const items = [...bySeq.values()].sort((a, b) => a.seq - b.seq);
  const reads = [current.lastReadSeq, next.lastReadSeq].filter((r): r is number => r !== undefined);
  return {
    items,
    hasEarlier: direction === "before" ? next.hasEarlier : current.hasEarlier,
    lastSeq: Math.max(current.lastSeq, next.lastSeq, maxSeqOf(items)),
    lastReadSeq: reads.length === 0 ? undefined : Math.max(...reads),
    // Earlier messages say nothing new about the conversation now: it stays as the newest read found it.
    closed: direction === "before" ? current.closed : next.closed,
  };
}

/**
 * The highest sequence held with no gap below it, counted from the lowest message held: where a catch-up reads `after`, and the newest a
 * read marker may claim. 0 when nothing is held. A message stored past a gap (an own send whose earlier neighbour was never delivered)
 * does not raise it, so the next catch-up fills the gap.
 */
export function contiguousTop(items: readonly ChatItem[]): number {
  let top = items[0]?.seq ?? 0;
  for (const i of items) {
    if (i.seq > top + 1) break;
    top = Math.max(top, i.seq);
  }
  return top;
}

/**
 * The cached conversation with one more stored message (a send's answer). When it is the next sequence it is appended and, the viewer's
 * own, moves the cached read marker to it (the server moved it when storing). Past a gap it is kept all the same (never hidden), the
 * marker stays, and `gap` says a catch-up is needed to fill what lies between.
 */
export function withItem(current: ConversationPage | undefined, added: ChatItem): { page: ConversationPage; gap: boolean } {
  const base: ConversationPage = current ?? { items: [], hasEarlier: false, lastSeq: 0, closed: false };
  const top = contiguousTop(base.items);
  const gap = base.items.length > 0 && added.seq > top + 1;
  const merged = mergePage(base, { items: [added], hasEarlier: false, lastSeq: added.seq, closed: base.closed }, "after");
  if (gap || !added.mine) return { page: merged, gap };
  return { page: { ...merged, lastReadSeq: Math.max(merged.lastReadSeq ?? 0, contiguousTop(merged.items)) }, gap };
}

/**
 * A finished read merged with the cache as it is now, so nothing written to the cache while the read was under way is lost (a send's
 * answer, earlier messages): items unite by sequence; `hasEarlier` comes from whichever holds the lower first message. A fresh start
 * (`restart`: the newest page after a long absence) keeps nothing below its own first message, so the list never has a silent hole:
 * what lies between is reached with "Show earlier messages".
 */
export function mergeFetched(now: ConversationPage | undefined, fetched: ConversationPage, restart: boolean): ConversationPage {
  if (now === undefined) return mergePage(undefined, fetched, "newest");
  const fetchedFirst = fetched.items[0]?.seq;
  const kept = restart && fetchedFirst !== undefined ? { ...now, items: now.items.filter((i) => i.seq >= fetchedFirst) } : now;
  const keptFirst = kept.items[0]?.seq;
  const united = mergePage(kept, fetched, "after");
  const fetchedHoldsLowest = fetchedFirst !== undefined && (keptFirst === undefined || fetchedFirst <= keptFirst);
  const hasEarlier = restart || fetchedHoldsLowest || keptFirst === undefined ? fetched.hasEarlier : kept.hasEarlier;
  return { ...united, hasEarlier };
}

/**
 * Whether the stored copy of a pending send is already in `items`: the viewer's own message after the sequence the send started at, with
 * the same trimmed text. The stored view carries no client id, so this is the match; whichever arrives first (the send's answer or a
 * catch-up set off by the nudge), the message is shown once.
 */
export function claimedBy(items: readonly ChatItem[], pending: { body: string; afterSeq: number }): boolean {
  const body = pending.body.trim();
  return items.some((i) => i.mine && i.seq > pending.afterSeq && i.body.trim() === body);
}

const localDayKey = (d: Date) => `${String(d.getFullYear())}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;

/** "Today", "Yesterday" or "9 Dec 2026" for the local day of `value`, judged from `now`. */
export function dayLabel(value: string, now: () => Date): string {
  const date = new Date(value);
  const today = now();
  const yesterday = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 1);
  const key = localDayKey(date);
  if (key === localDayKey(today)) return "Today";
  if (key === localDayKey(yesterday)) return "Yesterday";
  return formatDate(date);
}

export interface DayGroup {
  key: string;
  label: string;
  items: ChatItem[];
}

/** Consecutive messages of the same local calendar day, each group labelled as `dayLabel` says. */
export function groupByDay(items: readonly ChatItem[], now: () => Date): DayGroup[] {
  const groups: DayGroup[] = [];
  for (const i of items) {
    const key = localDayKey(new Date(i.sentAt));
    const last = groups.at(-1);
    if (last?.key === key) last.items.push(i);
    else groups.push({ key, label: dayLabel(i.sentAt, now), items: [i] });
  }
  return groups;
}

/** "8:00 AM": the local time of an instant ("" when it is not a date). */
export function timeLabel(value: string): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  return formatTimeOfDay(`${String(date.getHours())}:${String(date.getMinutes()).padStart(2, "0")}`);
}

/** A colleague's last message: the time when it was today, else the date; undefined without one. */
export function colleagueLastMessage(value: string | null, now: () => Date): string | undefined {
  if (value === null) return undefined;
  return localDayKey(new Date(value)) === localDayKey(now()) ? timeLabel(value) : formatDate(value);
}

const statusRank: Record<ChatStatus, number> = { Online: 0, Away: 1, Offline: 2 };
const byName = new Intl.Collator("en", { sensitivity: "base" });

/** Active before inactive; then unread first; then Online, Away, Offline; then name; then id. */
export function orderColleagues(colleagues: readonly ChatColleague[]): ChatColleague[] {
  return [...colleagues].sort(
    (a, b) =>
      Number(!a.active) - Number(!b.active) ||
      Number(b.unread > 0) - Number(a.unread > 0) ||
      statusRank[a.status] - statusRank[b.status] ||
      byName.compare(a.displayName, b.displayName) ||
      (a.userId < b.userId ? -1 : a.userId > b.userId ? 1 : 0),
  );
}

/** Fills `bytes` with random values (as `crypto.getRandomValues`). */
export type RandomFill = (bytes: Uint8Array<ArrayBuffer>) => Uint8Array<ArrayBuffer>;

const platformRandom: RandomFill = (bytes) => crypto.getRandomValues(bytes);

/** A new client message id: a version 4 UUID from 16 random bytes. */
export function newClientMessageId(random: RandomFill = platformRandom): string {
  const bytes = random(new Uint8Array(16));
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x40;
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80;
  const hex = [...bytes].map((b) => b.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/** `ChatService.HasVisibleText`: a character that is not white space, a control character or a format character. */
const visibleText = /[^\s\p{Cc}\p{Cf}]/u;

/** What the server would refuse in a body: nothing visible, or more than 4,000 characters after trimming. */
export function bodyProblem(text: string): "empty" | "tooLong" | undefined {
  const trimmed = text.trim();
  if (!visibleText.test(trimmed)) return "empty";
  return trimmed.length > maxBodyLength ? "tooLong" : undefined;
}

export type SendFailureKind = "network" | "server" | "tooFast" | "invalidBody" | "cannotReceive" | "closed" | "notFound" | "refused" | "failed";

/** A send that failed. Its message is fixed: never the text, a title or anything else from the request or the answer. */
export class ChatSendError extends Error {
  override readonly name = "ChatSendError";
  readonly kind: SendFailureKind;
  readonly retryAfterSeconds: number | undefined;

  constructor(kind: SendFailureKind, retryAfterSeconds?: number) {
    super("The message was not sent.");
    this.kind = kind;
    this.retryAfterSeconds = retryAfterSeconds;
  }
}

/** Sends worth trying again with the same client id. */
export const retryable: ReadonlySet<SendFailureKind> = new Set(["network", "server", "tooFast", "failed"]);

/** Sorts a refused send; `retryAfter` is the answer's `Retry-After` header (whole seconds), if any. */
export function sendFailureOf(error: unknown, retryAfter: string | null): ChatSendError {
  if (error instanceof ChatSendError) return error;
  if (error instanceof NetworkError) return new ChatSendError("network");
  if (!(error instanceof ApiError)) return new ChatSendError("failed");
  if (error.status === 429) {
    const seconds = retryAfter !== null && /^\d+$/.test(retryAfter.trim()) ? Number(retryAfter.trim()) : undefined;
    return new ChatSendError("tooFast", seconds);
  }
  if (error.status >= 500) return new ChatSendError("server");
  if (error.status === 404) return new ChatSendError("notFound");
  if (error.status === 403) return new ChatSendError("refused");
  if (error.status === 409 && reasonCodeOf(error) === "chat-user-disabled") return new ChatSendError("cannotReceive");
  if (error.status === 409 && error.type === problemType("tenant-closed")) return new ChatSendError("closed");
  if (error.status === 400 && error.fieldErrors?.["body"] !== undefined) return new ChatSendError("invalidBody");
  return new ChatSendError("failed");
}

/** Within this many pixels of the end counts as "at the bottom". */
const bottomSlack = 24;

export function isAtBottom({ scrollTop, scrollHeight, clientHeight }: { scrollTop: number; scrollHeight: number; clientHeight: number }): boolean {
  return scrollHeight - scrollTop - clientHeight <= bottomSlack;
}

/**
 * Where the message list scrolls after it changed: to the end for the viewer's own send, or for new messages when it was already at the
 * end; for earlier messages loaded above, by their height, so what was on screen stays put. Undefined: leave it.
 */
export function nextScrollTop({
  change,
  wasAtBottom,
  prevHeight,
  newHeight,
  prevTop,
}: {
  change: "appended" | "own" | "prepended" | "none";
  wasAtBottom: boolean;
  prevHeight: number;
  newHeight: number;
  prevTop: number;
}): number | undefined {
  if (change === "own" || (change === "appended" && wasAtBottom)) return newHeight;
  if (change === "prepended") return prevTop + (newHeight - prevHeight);
  return undefined;
}
