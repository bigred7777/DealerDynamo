import { act, renderHook, screen, within } from "@testing-library/react";
import { QueryClientProvider } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { createQueryClient } from "../../../api/queryClient";
import { RealtimeProvider } from "../../../app/RealtimeProvider";
import { renderChat } from "../../../test/chatArea";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { fakeChatServer, fakeUserId } from "../../../test/fixtures/chat";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import type { ChatColleague } from "../chatModel";
import { chatKeys, useChatCountsLive, useColleagues, type Every } from "../chatQueries";
import { ColleagueList } from "./ColleagueList";
import { StatusDot } from "./StatusDot";
import { UnreadCount } from "./UnreadCount";

const now = () => new Date("2026-12-10T15:00:00Z");

describe("StatusDot", () => {
  it("Status_is_never_colour_alone", async () => {
    renderChat(
      <ul>
        <li>
          <StatusDot status="Online" />
        </li>
        <li>
          <StatusDot status="Away" />
        </li>
        <li>
          <StatusDot status="Offline" />
        </li>
      </ul>,
    );
    const items = screen.getAllByRole("listitem");
    expect(items.map((li) => li.textContent)).toEqual(["Online", "Away", "Offline"]);
    const dots = items.map((li) => li.querySelector("[data-status]"));
    for (const dot of dots) expect(dot).toHaveAttribute("aria-hidden", "true");
    // Each status has its own shape (class), not only its own colour.
    expect(new Set(dots.map((dot) => dot?.className)).size).toBe(3);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("can keep the word for screen readers only", () => {
    renderChat(<StatusDot status="Away" hideWord />);
    expect(screen.getByText("Away")).toBeInTheDocument();
  });
});

describe("UnreadCount", () => {
  it("Takes_its_own_screen_reader_words (the staff menu counts waiting dealerships)", () => {
    const waiting = (n: number) => (n === 1 ? "1 dealership waiting" : `${String(n)} dealerships waiting`);
    renderChat(
      <p>
        <UnreadCount count={1} label={waiting} /> <UnreadCount count={3} label={waiting} />
      </p>,
    );
    expect(screen.getByText("1 dealership waiting")).toBeInTheDocument();
    expect(screen.getByText("3 dealerships waiting")).toBeInTheDocument();
    expect(screen.queryByText(/unread/)).not.toBeInTheDocument();
  });

  it("Counts_read_as_unread", async () => {
    renderChat(
      <p>
        <UnreadCount count={3} /> <UnreadCount count={142} /> <UnreadCount count={0} />
      </p>,
    );
    const paragraph = screen.getByRole("paragraph");
    expect(within(paragraph).getByText("3 unread")).toBeInTheDocument();
    expect(within(paragraph).getByText("142 unread")).toBeInTheDocument();
    expect(within(paragraph).getByText("99+")).toHaveAttribute("aria-hidden", "true");
    expect(within(paragraph).getByText("3")).toHaveAttribute("aria-hidden", "true");
    expect(paragraph.textContent).not.toContain("0 unread");
    expect(await axe(document.body)).toHaveNoViolations();
  });
});

const colleague = (name: string, overrides: Partial<ChatColleague> = {}): ChatColleague => ({
  userId: fakeUserId(name.length * 7 + (name.codePointAt(0) ?? 0)),
  displayName: name,
  active: true,
  status: "Offline",
  threadId: null,
  unread: 0,
  lastMessageAt: null,
  ...overrides,
});

describe("ColleagueList", () => {
  it("orders, labels and links each colleague", async () => {
    const thread = "00000000-0000-4000-b000-000000000001";
    const hrefFor = vi.fn((c: ChatColleague) => (c.active ? `/chat/colleagues/${c.userId}` : `/chat/threads/${c.threadId ?? ""}`));
    renderChat(
      <ColleagueList
        now={now}
        hrefFor={hrefFor}
        colleagues={[
          colleague("Ari Away", { status: "Away" }),
          colleague("Gone Person", { active: false, threadId: thread, unread: 2, lastMessageAt: "2026-12-08T13:00:00Z" }),
          colleague("Olive Online", { status: "Online" }),
          colleague("Una Unread", { unread: 3, lastMessageAt: "2026-12-10T13:00:00Z" }),
        ]}
      />,
    );
    const list = screen.getByRole("list", { name: "Your colleagues" });
    const links = within(list).getAllByRole("link");
    expect(links.map((a) => a.textContent)).toEqual([
      "Una UnreadOffline33 unreadLast message 8:00 AM",
      "Olive OnlineOnlineNo messages yet",
      "Ari AwayAwayNo messages yet",
      "Gone PersonNo longer active22 unreadLast message 8 Dec 2026",
    ]);
    expect(links.at(-1)).toHaveAttribute("href", `/chat/threads/${thread}`);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("says when there is nobody to talk to", async () => {
    renderChat(<ColleagueList now={now} hrefFor={() => "/"} colleagues={[]} />);
    expect(screen.getByRole("heading", { name: "Nobody else at your dealership can chat yet" })).toBeInTheDocument();
    expect(screen.getByText("When your dealership adds more people, they appear here with their status.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});

describe("chat queries", () => {
  function wrapper() {
    const queryClient = createQueryClient({ retryDelay: 0 });
    const Wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>
        <RealtimeProvider session={{ kind: "dealer", accountId: fakeUserId(1) }}>{children}</RealtimeProvider>
      </QueryClientProvider>
    );
    return { queryClient, Wrapper };
  }

  it("Colleagues_are_re_read_every_minute_through_the_injected_interval", async () => {
    const fake = fakeChatServer({ caller: { kind: "dealer", userId: fakeUserId(1) }, users: [{ userId: fakeUserId(2), displayName: "Dana Example" }] });
    server.use(...fake.handlers);
    let tick: (() => void) | undefined;
    const every: Every = vi.fn((ms: number, run: () => void) => {
      expect(ms).toBe(60_000);
      tick = run;
      return () => {
        tick = undefined;
      };
    });
    const { Wrapper } = wrapper();
    const { result, unmount } = renderHook(() => useColleagues({ every }), { wrapper: Wrapper });
    await vi.waitFor(() => {
      expect(result.current.data?.map((c) => c.displayName)).toEqual(["Dana Example"]);
    });
    await appSettled();
    const reads = fake.requests.length;
    act(() => {
      tick?.();
    });
    await appSettled();
    expect(fake.requests.length).toBe(reads + 1);
    unmount();
    expect(tick).toBeUndefined();
  });

  it("Nudges_re_read_the_counts", async () => {
    const { queryClient, Wrapper } = wrapper();
    renderHook(() => {
      useChatCountsLive();
    }, { wrapper: Wrapper });
    await vi.waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    const invalidate = vi.spyOn(queryClient, "invalidateQueries");
    act(() => {
      fakeRealtime().emit("message", { threadId: "00000000-0000-4000-b000-000000000001", seq: 4 });
    });
    expect(invalidate.mock.calls.map(([filters]) => filters?.queryKey)).toEqual([chatKeys.summary, chatKeys.colleagues]);
    invalidate.mockClear();
    act(() => {
      fakeRealtime().emit("presence", { userId: fakeUserId(2) });
    });
    expect(invalidate.mock.calls.map(([filters]) => filters?.queryKey)).toEqual([chatKeys.colleagues]);
  });
});
