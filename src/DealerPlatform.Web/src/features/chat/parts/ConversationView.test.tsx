import { act, fireEvent, screen, within } from "@testing-library/react";
import { focusManager } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { useState } from "react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderChat, fakeOnScreen } from "../../../test/chatArea";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { fakeChatServer, fakeUserId, type FakeChatOptions, type SeedMessage } from "../../../test/fixtures/chat";
import { fakeTenantId } from "../../../test/fixtures/tenants";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { newClientMessageId, type RandomFill } from "../chatModel";
import { dealerThreadSource, staffSupportSource, type ConversationSource } from "../chatQueries";
import { ConversationView } from "./ConversationView";

const me = fakeUserId(1);
const dana = fakeUserId(2);
const lee = fakeUserId(3);
const tenant = fakeTenantId(1);
const staff = "11111111-1111-4111-8111-111111111111";
const otherStaff = "22222222-2222-4222-8222-222222222222";
const goneStaff = "33333333-3333-4333-8333-333333333333";
const clock = new Date("2026-12-10T15:00:00Z");
const now = () => clock;

/** Client ids from a counter: the n-th id is `idNumber(n)`. */
function counter() {
  let n = 0;
  const random: RandomFill = (bytes) => {
    n += 1;
    return bytes.fill(n);
  };
  return { random, made: () => n };
}
const idNumber = (n: number) => newClientMessageId((bytes) => bytes.fill(n));

function dealer(options: Partial<FakeChatOptions> = {}) {
  const fake = fakeChatServer({
    caller: { kind: "dealer", userId: me },
    users: [
      { userId: me, displayName: "Morgan Example" },
      { userId: dana, displayName: "Dana Example", status: "Online" },
      { userId: lee, displayName: "Lee Example" },
    ],
    staffAddresses: { [staff]: "agent@example.com" },
    now,
    ...options,
  });
  server.use(...fake.handlers);
  return fake;
}

const fromDana = (body: string): SeedMessage => ({ from: { user: dana }, body });
const many = (count: number, from = 1): SeedMessage[] => Array.from({ length: count }, (_, i) => fromDana(`Note ${String(from + i)}`));

function show(source: ConversationSource, extra: { kind?: "dealer" | "staff"; random?: RandomFill; onScreen?: ReturnType<typeof fakeOnScreen> } = {}) {
  return renderChat(<ConversationView source={source} now={now} {...(extra.random === undefined ? {} : { random: extra.random })} />, {
    kind: extra.kind ?? "dealer",
    ...(extra.onScreen === undefined ? {} : { onScreen: extra.onScreen }),
  });
}

const box = () => screen.findByRole("textbox", { name: "Message" });
const log = () => screen.getByRole("log", { name: "Messages" });
const arrivals = () => screen.getByTestId("chat-arrivals");
const sendPath = (thread: string) => `/api/chat/threads/${thread}/messages`;
/** Text queries for what is shown, not the composer's hidden announcement of the same words. */
const visibleOnly = { ignore: "script, style, [aria-live]" };
const closedWords = "This dealer is closed. You can read the conversation but not reply.";

afterEach(() => {
  vi.restoreAllMocks();
});

describe("ConversationView: sending", () => {
  it("Enter_sends_and_shift_enter_makes_a_new_line", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    show(dealerThreadSource(thread));
    const user = userEvent.setup();
    const input = await box();
    await user.type(input, "Hello{Shift>}{Enter}{/Shift}there");
    expect(input).toHaveValue("Hello\nthere");
    expect(fake.messages(thread)).toHaveLength(0);
    await user.keyboard("{Enter}");
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    expect(fake.messages(thread).map((m) => m.body)).toEqual(["Hello\nthere"]);
    expect(within(log()).getByText(/Hello\s+there/)).toBeInTheDocument();
  });

  it("Enter_never_sends_during_an_input_method_composition", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    show(dealerThreadSource(thread));
    const input = await box();
    fireEvent.change(input, { target: { value: "konnichiwa" } });
    fireEvent.compositionStart(input);
    fireEvent.keyDown(input, { key: "Enter" });
    fireEvent.keyDown(input, { key: "Enter", isComposing: true });
    fireEvent.compositionEnd(input);
    // Safari reports the Enter that ends a composition after compositionend.
    fireEvent.keyDown(input, { key: "Enter" });
    fireEvent.keyUp(input, { key: "Enter" });
    await appSettled();
    expect(fake.messages(thread)).toHaveLength(0);
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(fake.messages(thread)).toHaveLength(1);
    });
  });

  it("A_failed_send_keeps_the_text_and_retries_with_the_same_id", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    const ids = counter();
    show(dealerThreadSource(thread), { random: ids.random });
    const user = userEvent.setup();
    const input = await box();
    fake.failNext("POST", sendPath(thread), "network");
    await user.type(input, "Are you there?{Enter}");
    expect(await screen.findByText("Your message was not sent. Check your connection, then send it again.")).toBeInTheDocument();
    expect(input).toHaveValue("Are you there?");
    expect(screen.queryByText("Sending")).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    // The button goes while sending: focus is in the text box, not lost to the page.
    expect(input).toHaveFocus();
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    expect(input).toHaveFocus();
    expect(fake.messages(thread).map((m) => [m.body, m.clientMessageId])).toEqual([["Are you there?", idNumber(1)]]);
    expect(ids.made()).toBe(1);
  });

  it("Changing_the_text_after_a_failure_sends_a_new_message_with_a_new_id", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    const ids = counter();
    show(dealerThreadSource(thread), { random: ids.random });
    const user = userEvent.setup();
    const input = await box();
    fake.failNext("POST", sendPath(thread), 503);
    await user.type(input, "First{Enter}");
    expect(await screen.findByText(/problem on our side/)).toBeInTheDocument();
    await user.type(input, " try{Enter}");
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    expect(screen.queryByRole("button", { name: "Send again" })).not.toBeInTheDocument();
    expect(fake.messages(thread).map((m) => m.clientMessageId)).toEqual([idNumber(2)]);
  });

  it("Each_refusal_says_what_happened_and_keeps_the_text", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    show(dealerThreadSource(thread));
    const user = userEvent.setup();
    const input = await box();

    await user.type(input, "   {Enter}");
    expect(await screen.findByText("Write a message first.")).toBeInTheDocument();
    await user.clear(input);
    fireEvent.change(input, { target: { value: "x".repeat(4001) } });
    expect(screen.getByText("4,001 of 4,000 characters")).toBeInTheDocument();
    fireEvent.submit(input.closest("form") as HTMLFormElement);
    expect(await screen.findByText("A message can be at most 4,000 characters.")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method === "POST")).toEqual([]);

    fireEvent.change(input, { target: { value: "Busy?" } });
    fake.exhaustRateLimit();
    fireEvent.keyDown(input, { key: "Enter" });
    expect(await screen.findByText("You are sending messages too quickly. Wait 42 seconds, then send it again.")).toBeInTheDocument();
    expect(input).toHaveValue("Busy?");
    expect(screen.getByRole("button", { name: "Send again" })).toBeInTheDocument();

    fake.resetRateLimit();
    fake.setActive(dana, false);
    fireEvent.keyDown(input, { key: "Enter" });
    expect(await screen.findByText("This colleague can no longer receive messages. You can still read your conversation.", visibleOnly)).toBeInTheDocument();
    expect(input).toHaveValue("Busy?");
    expect(input).toHaveAttribute("readonly");
    expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
  });

  it("A_conversation_that_is_gone_says_so", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    show(dealerThreadSource(thread));
    const input = await box();
    fake.failNext("POST", sendPath(thread), 404);
    fireEvent.change(input, { target: { value: "Hello" } });
    fireEvent.keyDown(input, { key: "Enter" });
    expect(await screen.findByText("This conversation is no longer available to you.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Send again" })).not.toBeInTheDocument();
  });

  it("The_count_shows_from_3500_characters", async () => {
    const fake = dealer();
    show(dealerThreadSource(fake.seedDirect(dana)));
    const input = await box();
    fireEvent.change(input, { target: { value: "x".repeat(3499) } });
    expect(screen.queryByText(/of 4,000 characters/)).not.toBeInTheDocument();
    fireEvent.change(input, { target: { value: "x".repeat(3500) } });
    expect(screen.getByText("3,500 of 4,000 characters")).toBeInTheDocument();
  });

  it("The_box_is_read_only_while_sending_and_keeps_focus", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    show(dealerThreadSource(thread));
    const input = await box();
    const held = fake.hold("POST", sendPath(thread));
    input.focus();
    fireEvent.change(input, { target: { value: "Wait" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await held.arrived;
    expect(input).toHaveAttribute("readonly");
    expect(input).toHaveFocus();
    expect(within(log()).getByText("Sending")).toBeInTheDocument();
    fireEvent.keyDown(input, { key: "Enter" });
    held.release();
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    expect(fake.messages(thread)).toHaveLength(1);
    expect(fake.requests.filter((r) => r.method === "POST")).toHaveLength(1);
  });
});

describe("ConversationView: the stored copy", () => {
  it("Own_message_appears_once_after_the_stored_copy_arrives (the nudge wins the race)", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("Hi")]);
    show(dealerThreadSource(thread));
    const input = await box();
    await screen.findByText("Hi");
    const held = fake.holdAnswer("POST", sendPath(thread));
    fireEvent.change(input, { target: { value: "On my way" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await held.arrived;
    // The fake nudged the send once it was stored, before answering, as the server does.
    expect(fake.nudged).toEqual([{ type: "message", payload: { threadId: thread, seq: 2 } }]);
    await vi.waitFor(() => {
      expect(within(log()).queryByText("Sending")).not.toBeInTheDocument();
    });
    expect(within(log()).getAllByText("On my way")).toHaveLength(1);
    held.release();
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    await appSettled();
    expect(within(log()).getAllByText("On my way")).toHaveLength(1);
  });

  it("Own_message_appears_once_after_the_stored_copy_arrives (the answer wins the race)", async () => {
    const fake = dealer({ nudgeOwnSends: false });
    const thread = fake.seedDirect(dana, [fromDana("Hi")]);
    show(dealerThreadSource(thread));
    const input = await box();
    fireEvent.change(input, { target: { value: "On my way" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    fake.deliver({ type: "message", payload: { threadId: thread, seq: 2 } });
    await appSettled();
    expect(within(log()).getAllByText("On my way")).toHaveLength(1);
  });

  it("A_nudge_catches_up_with_after_and_one_for_another_conversation_reads_nothing", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("One")]);
    const other = fake.seedSupport(undefined, [{ from: { staff }, body: "Elsewhere" }]);
    show(dealerThreadSource(thread));
    await screen.findByText("One");
    await appSettled();
    const before = fake.requests.length;
    fake.deliver(fake.postAs({ staff }, other, "Still elsewhere").nudge);
    await appSettled();
    expect(fake.requests.length).toBe(before);
    fake.deliver(fake.postAs({ user: dana }, thread, "Two").nudge);
    expect(await screen.findByText("Two")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method === "GET").at(-1)).toMatchObject({ query: "?take=100&after=1" });
  });
});

describe("ConversationView: the list", () => {
  it("Opening_a_conversation_shows_its_newest_messages", async () => {
    // jsdom lays nothing out: the log is given a height and a taller content, as a browser would (found in a real browser, where a
    // conversation opened at its oldest loaded message).
    const heights = vi.spyOn(HTMLElement.prototype, "scrollHeight", "get").mockImplementation(function (this: HTMLElement) {
      return this.getAttribute("role") === "log" ? 5000 : 0;
    });
    const client = vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockImplementation(function (this: HTMLElement) {
      return this.getAttribute("role") === "log" ? 400 : 0;
    });
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(60));
    show(dealerThreadSource(thread));
    expect(await screen.findByText("Note 60")).toBeInTheDocument();
    expect(log().scrollTop).toBe(5000);
    heights.mockRestore();
    client.mockRestore();
  });

  it("Earlier_messages_load_on_request_and_focus_stays_put", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(120));
    show(dealerThreadSource(thread));
    expect(await screen.findByText("Note 120")).toBeInTheDocument();
    expect(screen.queryByText("Note 70")).not.toBeInTheDocument();
    await appSettled();
    const user = userEvent.setup();
    const earlier = screen.getByRole("button", { name: "Show earlier messages" });
    await user.click(earlier);
    expect(await screen.findByText("Note 21")).toBeInTheDocument();
    expect(earlier).toHaveFocus();
    expect(fake.requests.at(-1)).toMatchObject({ query: "?take=50&before=71" });
    await user.click(earlier);
    expect(await screen.findByText("Note 1")).toBeInTheDocument();
    // The button is gone (nothing earlier is left): focus goes to the line that says so, as the person's own action.
    await vi.waitFor(() => {
      expect(screen.getByText("This is the start of the conversation.")).toHaveFocus();
    });
    expect(arrivals()).toBeEmptyDOMElement();
  });

  it("Earlier_messages_answered_after_the_cache_was_cleared_create_nothing", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(120));
    const source = dealerThreadSource(thread);
    const view = show(source);
    await screen.findByText("Note 120");
    await appSettled();
    const held = fake.holdAnswer("GET", sendPath(thread));
    fireEvent.click(screen.getByRole("button", { name: "Show earlier messages" }));
    await held.arrived;
    // The session ends meanwhile: the page goes and the cache is cleared.
    view.unmount();
    view.queryClient.clear();
    held.release();
    await appSettled();
    expect(view.queryClient.getQueryData(source.key)).toBeUndefined();
    expect(view.queryClient.getQueryCache().getAll()).toHaveLength(0);
  });

  it("A_new_message_is_announced_politely_and_never_moves_focus", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("Earlier words")]);
    show(dealerThreadSource(thread));
    const input = await box();
    await screen.findByText("Earlier words");
    expect(log()).toHaveAttribute("aria-live", "off");
    expect(arrivals()).toHaveAttribute("aria-live", "polite");
    expect(arrivals()).toBeEmptyDOMElement();
    input.focus();
    fake.deliver(fake.postAs({ user: dana }, thread, "Private plans for Friday").nudge);
    expect(await screen.findByText("Private plans for Friday")).toBeInTheDocument();
    await vi.waitFor(() => {
      expect(arrivals()).toHaveTextContent("New message from Dana Example");
    });
    expect(arrivals().textContent).not.toContain("Private plans");
    expect(input).toHaveFocus();
    fake.postAs({ user: dana }, thread, "Second");
    fake.deliver(fake.postAs({ user: dana }, thread, "Third").nudge);
    await vi.waitFor(() => {
      expect(arrivals()).toHaveTextContent("2 new messages");
    });
    expect(input).toHaveFocus();
    // The viewer's own send is not announced.
    const lines = arrivals().childElementCount;
    fireEvent.change(input, { target: { value: "Mine" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    await appSettled();
    expect(arrivals().childElementCount).toBe(lines);
  });

  it("Messages_are_grouped_by_day_with_sender_and_time", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [
      { from: { user: dana }, body: "Old", sentAt: "2026-12-08T13:00:00.000Z" },
      { from: { user: dana }, body: "Late", sentAt: "2026-12-10T03:30:00.000Z" },
      { from: { user: me }, body: "Now", sentAt: "2026-12-10T14:05:00.000Z" },
    ]);
    show(dealerThreadSource(thread));
    await screen.findByText("Now");
    expect(within(log()).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toEqual(["8 Dec 2026", "Yesterday", "Today"]);
    const items = within(log()).getAllByRole("listitem").map((li) => li.querySelector("p")?.textContent);
    expect(items).toEqual(["Dana Example 8:00 AM", "Dana Example 10:30 PM", "You 9:05 AM"]);
  });
});

describe("ConversationView: who wrote it", () => {
  it("The_dealership_side_shows_only_the_servers_sender_for_others_and_You_for_mine", async () => {
    const fake = dealer();
    const support = fake.seedSupport(tenant, [
      { from: { staff }, body: "From support" },
      fromDana("From a colleague"),
      { from: { user: me }, body: "From me" },
    ]);
    show(dealerThreadSource(support));
    await screen.findByText("From me");
    const page = (await (await fetch(new URL(`/api/chat/threads/${support}/messages`, location.origin))).json()) as { items: { sender: string; mine: boolean }[] };
    const expected = page.items.map((m) => (m.mine ? "You" : m.sender));
    const shown = within(log())
      .getAllByRole("listitem")
      .map((li) => li.querySelector("p span")?.textContent);
    expect(shown).toEqual(expected);
    expect(shown).toEqual(["DealerDynamo support", "Dana Example", "You"]);
    expect(document.body.textContent).not.toContain("example.com");
  });

  it("Staff_see_You_the_address_DealerDynamo_staff_and_the_users_name", async () => {
    const fake = fakeChatServer({
      caller: { kind: "staff", subject: staff },
      users: [{ userId: dana, displayName: "Dana Example" }],
      tenants: [{ tenantId: tenant, name: "Example Motors" }],
      staffAddresses: { [staff]: "agent@example.com", [otherStaff]: "colleague@example.com" },
      now,
    });
    server.use(...fake.handlers);
    fake.seedSupport(tenant, [fromDana("Help"), { from: { staff }, body: "Mine" }, { from: { staff: otherStaff }, body: "Theirs" }, { from: { staff: goneStaff }, body: "Gone" }]);
    show(staffSupportSource(tenant), { kind: "staff" });
    await screen.findByText("Gone");
    expect(within(log()).getAllByRole("listitem").map((li) => li.querySelector("p span")?.textContent)).toEqual([
      "Dana Example",
      "You",
      "colleague@example.com",
      "DealerDynamo staff",
    ]);
    const input = await box();
    fireEvent.change(input, { target: { value: "Reply" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    expect(fake.messages(fake.seedSupport(tenant)).at(-1)).toMatchObject({ body: "Reply", staffSubject: staff });
  });

  it("A_dealer_closed_mid_visit_turns_the_box_into_a_line", async () => {
    const fake = fakeChatServer({ caller: { kind: "staff", subject: staff }, tenants: [{ tenantId: tenant, name: "Example Motors" }], now });
    server.use(...fake.handlers);
    show(staffSupportSource(tenant), { kind: "staff" });
    expect(await screen.findByText("No messages yet. Your reply starts the conversation with this dealer.")).toBeInTheDocument();
    const input = await box();
    fake.setTenantStatus(tenant, "Closed");
    fireEvent.change(input, { target: { value: "Too late" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
    });
    expect(screen.getByText("This dealer is closed. You can read the conversation but not reply.", visibleOnly)).toBeInTheDocument();
    expect(input).toHaveValue("Too late");
  });
});

describe("ConversationView: marking read", () => {
  const visibility = (state: "visible" | "hidden") => {
    vi.spyOn(document, "visibilityState", "get").mockReturnValue(state);
    act(() => {
      document.dispatchEvent(new Event("visibilitychange"));
    });
  };

  it("Read_is_marked_only_when_visible", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("One"), fromDana("Two")]);
    const onScreen = fakeOnScreen(false);
    vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
    show(dealerThreadSource(thread), { onScreen });
    await screen.findByText("Two");
    await appSettled();
    expect(fake.requests.filter((r) => r.method === "PUT")).toEqual([]);

    act(() => {
      onScreen.set(true);
    });
    await vi.waitFor(() => {
      expect(fake.lastRead(thread)).toBe(2);
    });

    visibility("hidden");
    fake.deliver(fake.postAs({ user: dana }, thread, "Three").nudge);
    await screen.findByText("Three");
    await appSettled();
    expect(fake.lastRead(thread)).toBe(2);

    visibility("visible");
    await vi.waitFor(() => {
      expect(fake.lastRead(thread)).toBe(3);
    });
    await appSettled();
    expect(fake.requests.filter((r) => r.method === "PUT")).toHaveLength(2);
  });

  it("A_failed_read_marker_tries_again_on_the_next_message_on_screen", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("One")]);
    vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
    fake.failNext("PUT", `/api/chat/threads/${thread}/read`, 500);
    show(dealerThreadSource(thread));
    await screen.findByText("One");
    await appSettled();
    const puts = () => fake.requests.filter((r) => r.method === "PUT").length;
    expect(puts()).toBe(1);
    expect(fake.lastRead(thread)).toBe(0);

    // No timed retry; the next message on screen asks again, for the newest.
    fake.deliver(fake.postAs({ user: dana }, thread, "Two").nudge);
    await screen.findByText("Two");
    await vi.waitFor(() => {
      expect(fake.lastRead(thread)).toBe(2);
    });
    expect(puts()).toBe(2);
  });

  it("A_failed_read_marker_tries_again_when_the_window_regains_focus", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("One")]);
    vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
    fake.failNext("PUT", `/api/chat/threads/${thread}/read`, 500);
    show(dealerThreadSource(thread));
    await screen.findByText("One");
    await appSettled();
    expect(fake.lastRead(thread)).toBe(0);
    act(() => {
      focusManager.setFocused(false);
      focusManager.setFocused(true);
    });
    await vi.waitFor(() => {
      expect(fake.lastRead(thread)).toBe(1);
    });
    act(() => {
      focusManager.setFocused(undefined);
    });
  });

  it("Staff_reading_marks_nothing", async () => {
    const fake = fakeChatServer({ caller: { kind: "staff", subject: staff }, users: [{ userId: dana, displayName: "Dana Example" }], tenants: [{ tenantId: tenant, name: "Example Motors" }], now });
    server.use(...fake.handlers);
    fake.seedSupport(tenant, [fromDana("Help")]);
    show(staffSupportSource(tenant), { kind: "staff" });
    await screen.findByText("Help");
    await appSettled();
    expect(fake.requests.every((r) => r.method === "GET")).toBe(true);
  });
});

describe("ConversationView: accessibility of every state", () => {
  it("loading", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    const held = fake.hold("GET", sendPath(thread));
    show(dealerThreadSource(thread));
    await held.arrived;
    expect(screen.getByText("Loading the conversation")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    await appSettled();
  });

  it("empty", async () => {
    const fake = dealer();
    show(dealerThreadSource(fake.seedDirect(dana)));
    expect(await screen.findByText("No messages yet.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("full, with a failed send", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(60));
    show(dealerThreadSource(thread));
    const input = await box();
    await screen.findByText("Note 60");
    fake.failNext("POST", sendPath(thread), "network");
    fireEvent.change(input, { target: { value: "x".repeat(3600) } });
    fireEvent.keyDown(input, { key: "Enter" });
    await screen.findByRole("button", { name: "Send again" });
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("closed", async () => {
    const fake = fakeChatServer({ caller: { kind: "staff", subject: staff }, tenants: [{ tenantId: tenant, name: "Example Motors", status: "Closed" }], now });
    server.use(...fake.handlers);
    show(staffSupportSource(tenant), { kind: "staff" });
    expect(await screen.findByText("This dealer is closed. You can read the conversation but not reply.")).toBeInTheDocument();
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("read only from the start (an inactive colleague)", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("Bye")]);
    show(dealerThreadSource(thread, { canWrite: false, closedLine: "Dana Example is no longer active at your dealership. You can read your conversation but not send new messages." }));
    expect(await screen.findByText(/is no longer active at your dealership/)).toBeInTheDocument();
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});

/** The texts of the messages in the list, in order (the pending one included). */
const shownBodies = () =>
  within(log())
    .getAllByRole("listitem")
    .map((li) => li.querySelectorAll("p")[1]?.textContent ?? "");

describe("ConversationView: never loses or drops a message around a send", () => {
  it("A_message_missed_before_my_send_is_still_shown", async () => {
    const fake = dealer({ nudgeOwnSends: false });
    const thread = fake.seedDirect(dana, [fromDana("One"), fromDana("Two"), fromDana("Three")]);
    show(dealerThreadSource(thread));
    const input = await box();
    await screen.findByText("Three");
    await appSettled();
    fake.postAs({ user: dana }, thread, "Missed one"); // its nudge is lost
    fireEvent.change(input, { target: { value: "Mine" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    await vi.waitFor(() => {
      expect(shownBodies()).toEqual(["One", "Two", "Three", "Missed one", "Mine"]);
    });
    await appSettled();
    expect(fake.lastRead(thread)).toBe(5);
  });

  it("A_send_answered_during_a_refetch_stays", async () => {
    // A re-read on focus is under way (its answer, nothing new, is held) when the send is answered: the re-read must not undo it.
    const fake = dealer({ nudgeOwnSends: false });
    const thread = fake.seedDirect(dana, [fromDana("One"), fromDana("Two"), fromDana("Three")]);
    show(dealerThreadSource(thread));
    const input = await box();
    await screen.findByText("Three");
    await appSettled();
    const held = fake.holdAnswer("GET", sendPath(thread));
    act(() => {
      focusManager.setFocused(false);
      focusManager.setFocused(true);
    });
    await held.arrived;
    fireEvent.change(input, { target: { value: "Mine" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    held.release();
    await appSettled();
    focusManager.setFocused(undefined);
    expect(shownBodies()).toEqual(["One", "Two", "Three", "Mine"]);
  });

  it("A_send_past_a_message_still_being_read_stays", async () => {
    const fake = dealer({ nudgeOwnSends: false });
    const thread = fake.seedDirect(dana, [fromDana("One"), fromDana("Two"), fromDana("Three")]);
    show(dealerThreadSource(thread));
    const input = await box();
    await screen.findByText("Three");
    await appSettled();
    const held = fake.holdAnswer("GET", sendPath(thread));
    fake.deliver(fake.postAs({ user: dana }, thread, "Four").nudge);
    await held.arrived;
    fireEvent.change(input, { target: { value: "Mine" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    held.release();
    await appSettled();
    expect(shownBodies()).toEqual(["One", "Two", "Three", "Four", "Mine"]);
  });

  it("Earlier_messages_loaded_during_a_refetch_stay", async () => {
    const fake = dealer({ nudgeOwnSends: false });
    const thread = fake.seedDirect(dana, many(120));
    show(dealerThreadSource(thread));
    await screen.findByText("Note 120");
    await appSettled();
    const held = fake.holdAnswer("GET", sendPath(thread));
    fake.deliver(fake.postAs({ user: dana }, thread, "Note 121").nudge);
    await held.arrived;
    fireEvent.click(screen.getByRole("button", { name: "Show earlier messages" }));
    expect(await screen.findByText("Note 21")).toBeInTheDocument();
    held.release();
    await appSettled();
    expect(shownBodies()).toEqual(Array.from({ length: 101 }, (_, i) => `Note ${String(21 + i)}`));
  });

  it("An_own_send_asks_for_no_read_marker (the server moved it)", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("One"), fromDana("Two")]);
    show(dealerThreadSource(thread));
    const input = await box();
    await vi.waitFor(() => {
      expect(fake.lastRead(thread)).toBe(2);
    });
    await appSettled();
    const puts = () => fake.requests.filter((r) => r.method === "PUT").length;
    expect(puts()).toBe(1);
    fireEvent.change(input, { target: { value: "Mine" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
    await appSettled();
    expect(puts()).toBe(1);
  });
});

describe("ConversationView: catching up", () => {
  it("Catch_up_reads_every_page_without_a_gap", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(3));
    show(dealerThreadSource(thread));
    await screen.findByText("Note 3");
    await appSettled();
    let last;
    for (let n = 4; n <= 253; n += 1) last = fake.postAs({ user: dana }, thread, `Note ${String(n)}`);
    fake.deliver(last?.nudge);
    await screen.findByText("Note 253");
    await appSettled();
    expect(fake.requests.filter((r) => r.method === "GET").slice(-3).map((r) => r.query)).toEqual(["?take=100&after=3", "?take=100&after=103", "?take=100&after=203"]);
    expect(shownBodies()).toEqual(Array.from({ length: 253 }, (_, i) => `Note ${String(i + 1)}`));
  });

  it("After_a_long_absence_the_newest_page_is_shown", async () => {
    // Three full catch-up reads and more still to come: the newest page is shown, the old messages are dropped from the list (no silent
    // hole between them and the new ones), and "Show earlier messages" reaches the skipped middle, page by page.
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(3));
    show(dealerThreadSource(thread));
    await screen.findByText("Note 3");
    await appSettled();
    let last;
    for (let n = 4; n <= 403; n += 1) last = fake.postAs({ user: dana }, thread, `Note ${String(n)}`);
    fake.deliver(last?.nudge);
    await screen.findByText("Note 403");
    await appSettled();
    expect(fake.requests.filter((r) => r.method === "GET").slice(-4).map((r) => r.query)).toEqual([
      "?take=100&after=3",
      "?take=100&after=103",
      "?take=100&after=203",
      "?take=50",
    ]);
    expect(shownBodies()).toEqual(Array.from({ length: 50 }, (_, i) => `Note ${String(354 + i)}`));
    fireEvent.click(screen.getByRole("button", { name: "Show earlier messages" }));
    expect(await screen.findByText("Note 304")).toBeInTheDocument();
    expect(shownBodies()).toEqual(Array.from({ length: 100 }, (_, i) => `Note ${String(304 + i)}`));
  });
});

describe("ConversationView: earlier messages and a fresh start", () => {
  it("Earlier_messages_answered_after_a_long_absence_restart_leave_no_hole", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, many(120));
    show(dealerThreadSource(thread));
    await screen.findByText("Note 120");
    await appSettled();
    // "Show earlier" asks below 71; its answer waits while 400 messages arrive and the view starts again from the newest page.
    const held = fake.holdAnswer("GET", sendPath(thread));
    fireEvent.click(screen.getByRole("button", { name: "Show earlier messages" }));
    await held.arrived;
    let last;
    for (let n = 121; n <= 520; n += 1) last = fake.postAs({ user: dana }, thread, `Note ${String(n)}`);
    fake.deliver(last?.nudge);
    await screen.findByText("Note 520");
    await vi.waitFor(() => {
      expect(shownBodies()[0]).toBe("Note 471");
    });
    held.release();
    await appSettled();
    // The old page (21 to 70) is not put below the fresh start: no silent hole.
    expect(shownBodies()).toEqual(Array.from({ length: 50 }, (_, i) => `Note ${String(471 + i)}`));
    expect(screen.getByRole("button", { name: "Show earlier messages" })).toBeInTheDocument();
  });

  it("Earlier_messages_keep_the_conversation_closed", async () => {
    const fake = fakeChatServer({
      caller: { kind: "staff", subject: staff },
      tenants: [{ tenantId: tenant, name: "Example Motors" }],
      users: [{ userId: dana, displayName: "Dana Example", tenantId: tenant }],
      now,
    });
    server.use(...fake.handlers);
    fake.seedSupport(tenant, many(120));
    show(staffSupportSource(tenant), { kind: "staff" });
    await screen.findByText("Note 120");
    await appSettled();
    // An earlier page read while the dealer was open, answered after a later read found it closed.
    const held = fake.holdAnswer("GET", `/ops/tenants/${tenant}/chat/messages`);
    fireEvent.click(screen.getByRole("button", { name: "Show earlier messages" }));
    await held.arrived;
    fake.setTenantStatus(tenant, "Closed");
    const input = await box();
    fireEvent.change(input, { target: { value: "Too late" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(screen.getByText(closedWords, visibleOnly)).toBeInTheDocument();
    });
    // The re-read after the refusal has said "closed" (the line no longer rests on the refusal alone).
    await vi.waitFor(() => {
      expect(fake.requests.filter((r) => r.method === "GET").length).toBeGreaterThanOrEqual(3);
    });
    held.release();
    expect(await screen.findByText("Note 21")).toBeInTheDocument();
    await appSettled();
    expect(screen.getByText(closedWords, visibleOnly)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
  });
});

describe("ConversationView: switching conversation", () => {
  function Switcher({ first, second }: { first: ConversationSource; second: ConversationSource }) {
    const [source, setSource] = useState(first);
    return (
      <>
        <button
          type="button"
          onClick={() => {
            setSource(second);
          }}
        >
          Open the other conversation
        </button>
        <ConversationView source={source} now={now} random={ids.random} />
      </>
    );
  }
  let ids = counter();

  it("Switching_conversation_starts_clean", async () => {
    ids = counter();
    const fake = dealer();
    const withDana = fake.seedDirect(dana, many(5));
    const withLee = fake.seedDirect(lee, [{ from: { user: lee }, body: "Hello from Lee" }]);
    renderChat(<Switcher first={dealerThreadSource(withDana)} second={dealerThreadSource(withLee)} />);
    const input = await box();
    await vi.waitFor(() => {
      expect(fake.lastRead(withDana)).toBe(5);
    });
    // In the first conversation: a refused send leaves its line, its text and a failed attempt (client id 1).
    fake.setActive(dana, false);
    fireEvent.change(input, { target: { value: "Same words" } });
    fireEvent.keyDown(input, { key: "Enter" });
    expect(await screen.findByText("This colleague can no longer receive messages. You can still read your conversation.", visibleOnly)).toBeInTheDocument();
    await appSettled();

    fireEvent.click(screen.getByRole("button", { name: "Open the other conversation" }));
    await screen.findByText("Hello from Lee");
    // The read marker: the second conversation's newest (1) is marked although the first's was 5.
    await vi.waitFor(() => {
      expect(fake.lastRead(withLee)).toBe(1);
    });
    // The refusal line and the text typed for the first conversation are gone.
    expect(screen.queryByText(/can no longer receive messages/)).not.toBeInTheDocument();
    const second = await box();
    expect(second).toHaveValue("");
    expect(second).not.toHaveAttribute("readonly");
    // Arrivals are announced although their sequence is below the first conversation's.
    fake.deliver(fake.postAs({ user: lee }, withLee, "Lee again").nudge);
    await vi.waitFor(() => {
      expect(arrivals()).toHaveTextContent("New message from Lee Example");
    });
    // The failed attempt's client id is not reused for the same words here.
    fireEvent.change(second, { target: { value: "Same words" } });
    fireEvent.keyDown(second, { key: "Enter" });
    await vi.waitFor(() => {
      expect(second).toHaveValue("");
    });
    expect(fake.messages(withLee).at(-1)).toMatchObject({ body: "Same words", clientMessageId: idNumber(2) });
  });
});

describe("ConversationView: when writing ends", () => {
  it("A_refused_send_keeps_the_text_beside_a_plain_line_and_Discard_clears_it", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("Bye")]);
    show(dealerThreadSource(thread));
    const input = await box();
    fake.setActive(dana, false);
    fireEvent.change(input, { target: { value: "Unsent words" } });
    input.focus();
    fireEvent.keyDown(input, { key: "Enter" });
    const line = await screen.findByText("This colleague can no longer receive messages. You can still read your conversation.", visibleOnly);
    expect(line.tagName).toBe("P");
    expect(input).toHaveValue("Unsent words");
    expect(input).toHaveAttribute("readonly");
    expect(input).not.toHaveAttribute("aria-invalid");
    expect(input.getAttribute("aria-describedby")?.split(" ")).toContain(line.id);
    expect(screen.queryByText("Error:")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Discard" }));
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
    const alone = screen.getByText("This colleague can no longer receive messages. You can still read your conversation.", visibleOnly);
    expect(alone).toHaveFocus();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  /** How many times `text` stands in the page's polite live regions (each region's own words). */
  const saidPolitely = (text: string) =>
    [...document.querySelectorAll('[aria-live="polite"], [role="status"]')].filter((region) => region.textContent.includes(text)).length;

  it("A_refused_send_is_announced_once (dealership side)", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("Bye")]);
    show(dealerThreadSource(thread));
    const input = await box();
    const line = "This colleague can no longer receive messages. You can still read your conversation.";
    expect(saidPolitely(line)).toBe(0);
    fake.setActive(dana, false);
    fireEvent.change(input, { target: { value: "Unsent words" } });
    input.focus();
    fireEvent.keyDown(input, { key: "Enter" });
    await screen.findByText(line, { selector: "p[id]" });
    expect(saidPolitely(line)).toBe(1);
    expect(screen.queryByText("Error:")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // A re-read and Discard say nothing more.
    act(() => {
      fakeRealtime().emit("message", { threadId: thread, seq: 1 });
    });
    await appSettled();
    expect(saidPolitely(line)).toBe(1);
    await userEvent.setup().click(screen.getByRole("button", { name: "Discard" }));
    expect(saidPolitely(line)).toBe(1);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_refused_send_is_announced_once (staff side, dealer closed)", async () => {
    const fake = fakeChatServer({ caller: { kind: "staff", subject: staff }, tenants: [{ tenantId: tenant, name: "Example Motors" }], now });
    server.use(...fake.handlers);
    show(staffSupportSource(tenant), { kind: "staff" });
    const input = await box();
    const line = "This dealer is closed. You can read the conversation but not reply.";
    fake.setTenantStatus(tenant, "Closed");
    fireEvent.change(input, { target: { value: "Too late" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await vi.waitFor(() => {
      expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
    });
    // The re-read that finds the dealer closed has landed: still said once, never as an error.
    await appSettled();
    expect(saidPolitely(line)).toBe(1);
    expect(screen.queryByText("Error:")).not.toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Discard" }));
    expect(saidPolitely(line)).toBe(1);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Read_only_from_the_start_announces_nothing", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana, [fromDana("Bye")]);
    show(dealerThreadSource(thread, { canWrite: false }));
    const line = await screen.findByText("You can read this conversation but not send new messages.");
    expect(line).toBeInTheDocument();
    await appSettled();
    expect(saidPolitely("You can read this conversation")).toBe(0);
  });

  it("Writing_ending_with_an_empty_box_moves_focus_to_the_line", async () => {
    const fake = fakeChatServer({ caller: { kind: "staff", subject: staff }, tenants: [{ tenantId: tenant, name: "Example Motors" }], now });
    server.use(...fake.handlers);
    show(staffSupportSource(tenant), { kind: "staff" });
    const input = await box();
    await appSettled();
    input.focus();
    fake.setTenantStatus(tenant, "Closed");
    await vi.waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/staff"]);
    });
    act(() => {
      fakeRealtime().emit("support", { tenantId: tenant, seq: 1 });
    });
    const line = await screen.findByText("This dealer is closed. You can read the conversation but not reply.", visibleOnly);
    await vi.waitFor(() => {
      expect(line).toHaveFocus();
    });
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_conversation_that_is_gone_on_load_says_so_without_a_retry", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    fake.failNext("GET", sendPath(thread), 404);
    show(dealerThreadSource(thread));
    expect(await screen.findByRole("alert")).toHaveTextContent("This conversation is no longer available");
    expect(screen.queryByText(/Check your connection/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_conversation_that_failed_to_load_offers_to_try_again", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    server.use(http.get(sendPath(thread), () => HttpResponse.json({ title: "x" }, { status: 503 })));
    show(dealerThreadSource(thread));
    // A server error is not blamed on the connection.
    expect(await screen.findByRole("alert")).toHaveTextContent("The conversation could not be loadedThis is a problem on our side. Try again in a moment.");
    expect(screen.getByRole("button", { name: "Try again" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_conversation_that_could_not_be_reached_says_to_check_the_connection", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    server.use(http.get(sendPath(thread), () => HttpResponse.error()));
    show(dealerThreadSource(thread));
    expect(await screen.findByRole("alert")).toHaveTextContent("The conversation could not be loadedCheck your connection and try again.");
  });
});
