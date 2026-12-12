import { act } from "@testing-library/react";
import type { ReactElement, ReactNode } from "react";
import { ChatTimingContext, type ChatTiming } from "../features/chat/dealer/chatTiming";
import { fakeAccountServer, fakeMe } from "./fakeAccount";
import { fakeChatServer, fakeUserId, type ChatUserFixture, type FakeChatOptions, type FakeChatServer } from "./fixtures/chat";
import { renderApp, type RenderAppOptions, type RenderAppResult } from "./renderApp";
import { server } from "./server";

/** A clock and timers for the dealership's chat area that move only when the test says: `advance(ms)` runs what falls due, in order. */
export interface FakeChatTiming {
  timing: ChatTiming;
  /** The fake time, in milliseconds. */
  at(): number;
  /** Moves the clock on by `ms`, running each one-off and repeating timer as it falls due (inside `act`). */
  advance(ms: number): void;
  /** Repeating timers now running, by interval. */
  everyCount(ms: number): number;
}

export function fakeChatTiming(start = new Date("2026-12-10T15:00:00Z")): FakeChatTiming {
  let now = start.getTime();
  let order = 0;
  const timers = new Map<number, { due: number; run: () => void; every?: number }>();
  const add = (due: number, run: () => void, every?: number) => {
    order += 1;
    const id = order;
    timers.set(id, every === undefined ? { due, run } : { due, run, every });
    return () => {
      timers.delete(id);
    };
  };
  const timing: ChatTiming = {
    now: () => new Date(now),
    every: (ms, run) => add(now + ms, run, ms),
    after: (ms, run) => add(now + ms, run),
  };
  const advance = (ms: number) => {
    const target = now + ms;
    for (;;) {
      let next: [number, { due: number; run: () => void; every?: number }] | undefined;
      for (const entry of timers) if (entry[1].due <= target && (next === undefined || entry[1].due < next[1].due)) next = entry;
      if (next === undefined) break;
      const [id, timer] = next;
      now = Math.max(now, timer.due);
      if (timer.every === undefined) timers.delete(id);
      else timer.due += timer.every;
      act(() => {
        timer.run();
      });
    }
    now = target;
  };
  return {
    timing,
    at: () => now,
    advance,
    everyCount: (ms) => [...timers.values()].filter((t) => t.every === ms).length,
  };
}

export const me = fakeMe.userId;
export const morgan = fakeUserId(2);
export const drew = fakeUserId(3);
export const casey = fakeUserId(4);
export const riley = fakeUserId(5);
export const pat = fakeUserId(6);

/** The dealership's people as the fake chat server knows them (the signed-in user first). */
export const people: ChatUserFixture[] = [
  { userId: me, displayName: fakeMe.displayName },
  { userId: morgan, displayName: "Morgan Lee", status: "Away" },
  { userId: drew, displayName: "Drew Santos" },
  { userId: casey, displayName: "Casey Nguyen", status: "Online" },
  { userId: riley, displayName: "Riley Patel", status: "Online" },
];

export interface DealerChatOptions {
  admin?: boolean;
  supportPermission?: boolean;
  users?: ChatUserFixture[];
  chat?: Partial<FakeChatOptions>;
  routes?: RenderAppOptions["routes"];
  timing?: FakeChatTiming;
}

export interface DealerChat {
  account: ReturnType<typeof fakeAccountServer>;
  chat: FakeChatServer;
  clock: FakeChatTiming;
}

/** A signed-in dealership user (an administrator if `admin`) and the fake chat server for them: their handlers are in use. */
export function dealerChat({ admin = false, supportPermission = true, users = people, chat = {}, timing }: DealerChatOptions = {}): DealerChat {
  const account = fakeAccountServer({ kind: "dealerUser", admin, session: "full" });
  const fake = fakeChatServer({
    caller: { kind: "dealer", userId: me, supportPermission },
    tenantId: fakeMe.tenantId,
    users,
    ...chat,
  });
  server.use(...account.handlers, ...fake.handlers);
  return { account, chat: fake, clock: timing ?? fakeChatTiming() };
}

/** Renders the app at `route` with the chat area's fake clock and timers. */
export function renderDealerChat(route: string, rig: DealerChat, options: RenderAppOptions & { extra?: ReactNode } = {}): RenderAppResult {
  const wrap = (app: ReactElement) => <ChatTimingContext value={rig.clock.timing}>{app}</ChatTimingContext>;
  const { extra, ...rest } = options;
  return renderApp(route, extra, { ...rest, wrap });
}
