import { act, fireEvent, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderChat, fakeOnScreen } from "../../../test/chatArea";
import { fakeChatServer, fakeUserId, type FakeChatOptions, type SeedMessage } from "../../../test/fixtures/chat";
import { fakeTenantId } from "../../../test/fixtures/tenants";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { newClientMessageId, type RandomFill } from "../chatModel";
import { dealerThreadSource, staffSupportSource, type ConversationSource } from "../chatQueries";
import { ConversationView } from "./ConversationView";

const me = fakeUserId(1);
const dana = fakeUserId(2);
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
    await vi.waitFor(() => {
      expect(input).toHaveValue("");
    });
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
    expect(await screen.findByText("This colleague can no longer receive messages. You can still read your conversation.")).toBeInTheDocument();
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
    fake.deliver({ type: "message", payload: { threadId: thread, seq: 2 } });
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
    const fake = dealer();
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
    expect(screen.getByText("This dealer is closed. You can read the conversation but not reply.")).toBeInTheDocument();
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

  it("failed", async () => {
    const fake = dealer();
    const thread = fake.seedDirect(dana);
    fake.failNext("GET", sendPath(thread), 404);
    show(dealerThreadSource(thread));
    expect(await screen.findByRole("alert")).toHaveTextContent("The conversation could not be loaded");
    expect(await axe(document.body)).toHaveNoViolations();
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
