import { describe, expect, it } from "vitest";
import { ApiError, NetworkError } from "../../api/problem";
import { sendFailureWords } from "./chatWords";
import {
  bodyProblem,
  claimedBy,
  colleagueLastMessage,
  contiguousTop,
  groupByDay,
  isAtBottom,
  mergeFetched,
  mergePage,
  newClientMessageId,
  nextScrollTop,
  orderColleagues,
  sendFailureOf,
  timeLabel,
  type ChatColleague,
  type ChatItem,
  type ConversationPage,
  withItem,
} from "./chatModel";

const item = (seq: number, overrides: Partial<ChatItem> = {}): ChatItem => ({
  seq,
  sender: "Dana Example",
  mine: false,
  ours: false,
  body: `m${String(seq)}`,
  sentAt: `2026-12-10T${String(10 + seq).padStart(2, "0")}:00:00.000Z`,
  ...overrides,
});
const page = (seqs: number[], overrides: Partial<ConversationPage> = {}): ConversationPage => ({
  items: seqs.map((s) => item(s)),
  hasEarlier: (seqs[0] ?? 0) > 1,
  lastSeq: seqs.at(-1) ?? 0,
  closed: false,
  ...overrides,
});

describe("mergePage", () => {
  it("newest replaces what was there", () => {
    expect(mergePage(page([1, 2]), page([8, 9]), "newest").items.map((i) => i.seq)).toEqual([8, 9]);
  });

  it("after appends, keeps hasEarlier, never duplicates a sequence", () => {
    const merged = mergePage(page([4, 5]), page([5, 6, 7], { hasEarlier: true, lastReadSeq: 3 }), "after");
    expect(merged.items.map((i) => i.seq)).toEqual([4, 5, 6, 7]);
    expect(merged).toMatchObject({ hasEarlier: true, lastSeq: 7, lastReadSeq: 3 });
  });

  it("before prepends and takes its hasEarlier", () => {
    const merged = mergePage(page([4, 5]), page([1, 2, 3]), "before");
    expect(merged.items.map((i) => i.seq)).toEqual([1, 2, 3, 4, 5]);
    expect(merged.hasEarlier).toBe(false);
  });

  it("an earlier page keeps the conversation's closed flag as it is", () => {
    expect(mergePage(page([60], { closed: true }), page([10], { closed: false, hasEarlier: true }), "before").closed).toBe(true);
    expect(mergePage(page([60], { closed: false }), page([10], { closed: true, hasEarlier: true }), "before").closed).toBe(false);
  });

  it("the read marker never moves backwards and the newest closed flag wins", () => {
    const merged = mergePage(page([4], { lastReadSeq: 4 }), page([], { lastSeq: 4, lastReadSeq: 2, closed: true }), "after");
    expect(merged).toMatchObject({ lastReadSeq: 4, closed: true });
  });
});

describe("contiguousTop", () => {
  it("is the highest sequence with no gap below it in what is held", () => {
    expect(contiguousTop(page([]).items)).toBe(0);
    expect(contiguousTop(page([1, 2, 3]).items)).toBe(3);
    expect(contiguousTop(page([1, 2, 3, 5]).items)).toBe(3);
    expect(contiguousTop(page([41, 42, 44, 45]).items)).toBe(42);
  });
});

describe("withItem", () => {
  it("appends the next sequence and moves an own message's read marker", () => {
    const result = withItem(page([1, 2, 3], { lastReadSeq: 1 }), item(4, { mine: true }));
    expect(result.gap).toBe(false);
    expect(result.page.items.map((i) => i.seq)).toEqual([1, 2, 3, 4]);
    expect(result.page.lastReadSeq).toBe(4);
  });

  it("keeps a stored copy past a gap, says so, and does not mark past the gap", () => {
    const result = withItem(page([1, 2, 3], { lastReadSeq: 3 }), item(5, { mine: true }));
    expect(result.gap).toBe(true);
    expect(result.page.items.map((i) => i.seq)).toEqual([1, 2, 3, 5]);
    expect(result.page.lastReadSeq).toBe(3);
  });

  it("someone else's message never moves the read marker", () => {
    expect(withItem(page([1], { lastReadSeq: 1 }), item(2)).page.lastReadSeq).toBe(1);
  });
});

describe("mergeFetched", () => {
  it("keeps what was written to the cache while the read was under way", () => {
    const now = page([1, 2, 3, 5]);
    const fetched = page([1, 2, 3, 4], { lastReadSeq: 3 });
    expect(mergeFetched(now, fetched, false).items.map((i) => i.seq)).toEqual([1, 2, 3, 4, 5]);
  });

  it("takes hasEarlier from whichever holds the lower first message", () => {
    const now = page([11, 12, 13], { hasEarlier: true });
    const earlierLoaded = page([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], { hasEarlier: false });
    expect(mergeFetched(earlierLoaded, page([13, 14], { hasEarlier: true }), false).hasEarlier).toBe(false);
    expect(mergeFetched(now, page([13, 14], { hasEarlier: true }), false).hasEarlier).toBe(true);
  });

  it("a fresh start keeps nothing below its first message, so no silent hole is left", () => {
    const merged = mergeFetched(page([1, 2, 3]), page([354, 355], { hasEarlier: true }), true);
    expect(merged.items.map((i) => i.seq)).toEqual([354, 355]);
    expect(merged.hasEarlier).toBe(true);
  });
});

describe("claimedBy", () => {
  const pending = { body: "On my way", afterSeq: 5 };
  it("a mine message after the send with the same trimmed body claims the pending one", () => {
    expect(claimedBy([item(6, { mine: true, body: "On my way" })], pending)).toBe(true);
  });
  it("an older own message, another body or someone else's message does not", () => {
    expect(claimedBy([item(5, { mine: true, body: "On my way" })], pending)).toBe(false);
    expect(claimedBy([item(6, { mine: true, body: "Other" })], pending)).toBe(false);
    expect(claimedBy([item(6, { body: "On my way" })], pending)).toBe(false);
  });
});

describe("groupByDay", () => {
  const now = () => new Date("2026-12-10T15:00:00Z");
  it("labels Today, Yesterday, then the date, on the viewer's local day (New York)", () => {
    const groups = groupByDay(
      [
        item(1, { sentAt: "2026-12-08T15:00:00Z" }),
        item(2, { sentAt: "2026-12-10T03:00:00Z" }), // 9 Dec, 10:00 PM in New York
        item(3, { sentAt: "2026-12-10T13:00:00Z" }),
        item(4, { sentAt: "2026-12-10T14:00:00Z" }),
      ],
      now,
    );
    expect(groups.map((g) => [g.label, g.items.map((i) => i.seq)])).toEqual([
      ["8 Dec 2026", [1]],
      ["Yesterday", [2]],
      ["Today", [3, 4]],
    ]);
  });
});

describe("timeLabel and colleagueLastMessage", () => {
  it("reads 8:00 AM in the viewer's zone", () => {
    expect(timeLabel("2026-12-10T13:00:00Z")).toBe("8:00 AM");
    expect(timeLabel("2026-12-10T04:05:00Z")).toBe("11:05 PM");
  });
  it("a colleague's last message is a time today, else a date", () => {
    const now = () => new Date("2026-12-10T15:00:00Z");
    expect(colleagueLastMessage("2026-12-10T13:00:00Z", now)).toBe("8:00 AM");
    expect(colleagueLastMessage("2026-12-08T13:00:00Z", now)).toBe("8 Dec 2026");
    expect(colleagueLastMessage(null, now)).toBeUndefined();
  });
});

describe("newClientMessageId", () => {
  it("is a version 4 UUID built from the given random bytes", () => {
    const id = newClientMessageId((bytes) => bytes.fill(0xab));
    expect(id).toBe("abababab-abab-4bab-abab-abababababab");
  });
  it("defaults to the platform's random source", () => {
    expect(newClientMessageId()).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  });
});

describe("bodyProblem", () => {
  it("mirrors the server: a visible character, at most 4,000 after trimming", () => {
    expect(bodyProblem("  \n​ ")).toBe("empty");
    expect(bodyProblem(`  ${"x".repeat(4000)} `)).toBeUndefined();
    expect(bodyProblem("x".repeat(4001))).toBe("tooLong");
    expect(bodyProblem("Hi")).toBeUndefined();
  });
});

describe("orderColleagues", () => {
  const colleague = (name: string, overrides: Partial<ChatColleague> = {}): ChatColleague => ({
    userId: `id-${name}`,
    displayName: name,
    active: true,
    status: "Offline",
    threadId: null,
    unread: 0,
    lastMessageAt: null,
    ...overrides,
  });
  it("active before inactive, then unread, then Online, Away, Offline, then name, then id", () => {
    const ordered = orderColleagues([
      colleague("Zed", { active: false, unread: 4 }),
      colleague("Bea", { status: "Offline" }),
      colleague("Ann", { status: "Away" }),
      colleague("Cal", { status: "Online" }),
      colleague("Dee", { status: "Offline", unread: 1 }),
      colleague("Abe", { status: "Away" }),
      colleague("Ann", { status: "Away", userId: "id-Ann-0" }),
    ]);
    expect(ordered.map((c) => c.userId)).toEqual(["id-Dee", "id-Cal", "id-Abe", "id-Ann", "id-Ann-0", "id-Bea", "id-Zed"]);
  });
});

describe("sendFailureOf", () => {
  it("sorts each refusal", () => {
    expect(sendFailureOf(new NetworkError(new Error("x")), null).kind).toBe("network");
    expect(sendFailureOf(new ApiError(503, "x"), null).kind).toBe("server");
    expect(sendFailureOf(new ApiError(429, "x"), "12")).toMatchObject({ kind: "tooFast", retryAfterSeconds: 12 });
    expect(sendFailureOf(new ApiError(429, "x"), "soon").retryAfterSeconds).toBeUndefined();
    expect(sendFailureOf(new ApiError(400, "x", { fieldErrors: { body: ["Required."] } }), null).kind).toBe("invalidBody");
    expect(sendFailureOf(new ApiError(400, "x", { fieldErrors: { clientMessageId: ["Required."] } }), null).kind).toBe("failed");
    expect(sendFailureOf(new ApiError(409, "x", { reasonCode: "chat-user-disabled" }), null).kind).toBe("cannotReceive");
    expect(sendFailureOf(new ApiError(409, "x", { type: "https://dealer-platform/errors/tenant-closed" }), null).kind).toBe("closed");
    expect(sendFailureOf(new ApiError(404, "x"), null).kind).toBe("notFound");
    expect(sendFailureOf(new ApiError(403, "x"), null).kind).toBe("refused");
  });
  it("a staff refusal is not said as a dealer not found", () => {
    expect(sendFailureWords("refused", "staff")).toBe("You do not have access to this dealer.");
    expect(sendFailureWords("notFound", "staff")).toBe("This dealer was not found.");
    expect(sendFailureWords("refused", "dealer")).toBe("This conversation is no longer available to you.");
  });
  it("its message never carries anything from the request", () => {
    expect(sendFailureOf(new ApiError(400, "Secret words"), null).message).toBe("The message was not sent.");
  });
});

describe("scrolling", () => {
  it("isAtBottom allows a little slack", () => {
    expect(isAtBottom({ scrollTop: 480, scrollHeight: 1000, clientHeight: 500 })).toBe(true);
    expect(isAtBottom({ scrollTop: 300, scrollHeight: 1000, clientHeight: 500 })).toBe(false);
  });
  it("sticks to the bottom only when already there, always for an own send, and keeps the place when earlier messages load", () => {
    const base = { prevHeight: 1000, newHeight: 1300, prevTop: 200 };
    expect(nextScrollTop({ ...base, change: "appended", wasAtBottom: true })).toBe(1300);
    expect(nextScrollTop({ ...base, change: "appended", wasAtBottom: false })).toBeUndefined();
    expect(nextScrollTop({ ...base, change: "own", wasAtBottom: false })).toBe(1300);
    expect(nextScrollTop({ ...base, change: "prepended", wasAtBottom: false })).toBe(500);
    expect(nextScrollTop({ ...base, change: "none", wasAtBottom: true })).toBeUndefined();
  });
});
