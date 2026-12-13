import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { declareNoChat } from "../../../test/chatSilence";
import { fakeAccountServer } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { fakeUserId, type ChatUserFixture, type SeedMessage } from "../../../test/fixtures/chat";
import { fakeTenantId } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderApp } from "../../../test/renderApp";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { manualEvery, otherStaff, otherStaffAddress, removedStaff, renderStaffChat, staffChat, staffMe, type StaffChatDealer } from "../../../test/staffChat";

const harbor = fakeTenantId(0x11);
const lakeside = fakeTenantId(0x12);
const ridgeline = fakeTenantId(0x13);
const bayside = fakeTenantId(0x14);
const summit = fakeTenantId(0x15);
const unknown = fakeTenantId(0x99);

const jordan = fakeUserId(0x21);
const sky = fakeUserId(0x22);
const robin = fakeUserId(0x23);
const taylor = fakeUserId(0x24);
const casey = fakeUserId(0x25);

const dealers: StaffChatDealer[] = [
  { tenantId: harbor, name: "Harbor Motors", status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" },
  { tenantId: lakeside, name: "Lakeside Auto Group", status: "Active" },
  { tenantId: ridgeline, name: "Ridgeline Imports", status: "Suspended" },
  { tenantId: bayside, name: "Bayside Auto Group", status: "Closed" },
  { tenantId: summit, name: "Summit Family Dealerships", status: "Active" },
];

const users: ChatUserFixture[] = [
  { userId: jordan, displayName: "Jordan Reyes", tenantId: harbor },
  { userId: sky, displayName: "Sky Morgan", tenantId: lakeside },
  { userId: robin, displayName: "Robin Hale", tenantId: ridgeline },
  { userId: taylor, displayName: "Taylor Brooks", tenantId: bayside },
  { userId: casey, displayName: "Casey Nguyen", tenantId: summit },
];

const fromUser = (user: string, body: string, sentAt: string): SeedMessage => ({ from: { user }, body, sentAt });
const fromStaff = (staff: string, body: string, sentAt: string): SeedMessage => ({ from: { staff }, body, sentAt });

const reconnectLine = "Reconnecting. New messages may be delayed.";
const closedLine = "This dealer is closed. You can read the conversation but not reply.";
const emptyLine = "No messages yet. Your reply starts the conversation with this dealer.";

const menu = () => screen.getByRole("navigation", { name: "Main menu" });
const chatLink = () => within(menu()).getByRole("link", { name: /^Dealer chat/ });
const inboxTable = () => screen.getByRole("table", { name: "Dealerships with a support conversation, waiting first" });
/** The inbox's rows as their cells' text: dealer, account, conversation, last message. */
const inboxRows = () =>
  within(inboxTable())
    .getAllByRole("row")
    .slice(1)
    .map((row) => [...row.querySelectorAll("th, td")].map((cell) => cell.textContent));
const rowDealers = () => inboxRows().map((row) => row[0]);

/** Every request the mock API received in this test, with the two "view as" headers. */
function recordRequests() {
  const seen: { method: string; path: string; impersonation: boolean }[] = [];
  const listener = ({ request }: { request: Request }) => {
    seen.push({
      method: request.method,
      path: new URL(request.url).pathname,
      impersonation: request.headers.has("X-Impersonate-Tenant") || request.headers.has("X-Impersonation-Session"),
    });
  };
  server.events.on("request:start", listener);
  return {
    seen,
    stop: () => {
      server.events.removeListener("request:start", listener);
    },
  };
}

/** Harbor waiting since 9 Dec 2026, 2:47 PM (New York), nothing else. */
function harborWaiting() {
  const rig = staffChat(dealers, { users });
  const thread = rig.chat.seedSupport(harbor, [fromUser(jordan, "Who do we talk to about a paid contract?", "2026-12-09T19:47:00Z")]);
  return { rig, thread };
}

describe("staff dealer chat", () => {
  // The staff console never reaches the dealership's chat paths.
  beforeEach(() => {
    declareNoChat();
  });

  it("Waiting_dealers_come_first_longest_wait_first", async () => {
    const rig = staffChat(dealers, { users });
    // Seeded out of order: the page shows the server's order as it is.
    rig.chat.seedSupport(lakeside, [fromUser(sky, "Question", "2026-12-09T15:00:00Z"), fromStaff(otherStaff, "Answer", "2026-12-10T14:00:00Z")]);
    rig.chat.seedSupport(harbor, [fromUser(jordan, "Question", "2026-12-09T19:47:00Z")]);
    rig.chat.seedSupport(summit, [fromUser(casey, "Question", "2026-12-04T15:00:00Z"), fromStaff(staffMe, "Answer", "2026-12-05T15:00:00Z")]);
    rig.chat.seedSupport(ridgeline, [fromUser(robin, "Question", "2026-12-01T21:05:00Z")]);
    rig.chat.seedSupport(bayside, [fromUser(taylor, "Please close our account", "2026-11-28T14:55:00Z")]);
    renderStaffChat(paths.staffChat.inbox);

    expect(await screen.findByRole("heading", { level: 1, name: "Dealer chat" })).toBeInTheDocument();
    await waitFor(() => {
      expect(rowDealers()).toEqual(["Ridgeline Imports", "Harbor Motors", "Lakeside Auto Group", "Summit Family Dealerships", "Bayside Auto Group"]);
    });
    expect(inboxRows()).toEqual([
      ["Ridgeline Imports", "Suspended", "Waiting since 1 Dec 2026, 4:05 PM EST", "1 Dec 2026, 4:05 PM EST"],
      ["Harbor Motors", "Trial", "Waiting since 9 Dec 2026, 2:47 PM EST", "9 Dec 2026, 2:47 PM EST"],
      ["Lakeside Auto Group", "Active", "Answered", "10 Dec 2026, 9:00 AM EST"],
      ["Summit Family Dealerships", "Active", "Answered", "5 Dec 2026, 10:00 AM EST"],
      // A Closed dealer is never waiting, and nobody can answer it.
      ["Bayside Auto Group", "Closed", "Closed. No reply possible.", "28 Nov 2026, 9:55 AM EST"],
    ]);
    expect(within(inboxTable()).getByRole("link", { name: "Harbor Motors" })).toHaveAttribute("href", `/chats/${harbor}`);
    expect(screen.getByText("2 dealerships waiting", { selector: "p" })).toBeInTheDocument();
    // Listed: every dealership with a support conversation, whoever wrote first.
    expect(screen.getByText("Dealerships with a support conversation. Waiting means the dealership's last message has no reply yet.")).toBeInTheDocument();
    expect(chatLink()).toHaveAccessibleName("Dealer chat 2 dealerships waiting");
    expect(chatLink()).toHaveAttribute("href", "/chats");
    expect(chatLink()).toHaveAttribute("aria-current", "page");
    expect(document.title).toBe("Dealer chat · DealerDynamo");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_support_nudge_updates_the_inbox_and_the_menu_count", async () => {
    const { rig } = harborWaiting();
    const app = renderStaffChat(paths.dealers);
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");
    });

    // A dealership that never wrote writes now: on any staff page, the menu count follows.
    const thread = rig.chat.seedSupport(summit);
    rig.chat.deliver(rig.chat.postAs({ user: casey }, thread, "Hello").nudge);
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 2 dealerships waiting");
    });

    await userEvent.setup().click(chatLink());
    await waitFor(() => {
      expect(rowDealers()).toEqual(["Harbor Motors", "Summit Family Dealerships"]);
    });
    expect(app.location()).toBe("/chats");

    // Another staff member answers Harbor: the row and the count follow, with no page action.
    const harborThread = rig.chat.seedSupport(harbor);
    rig.chat.deliver(rig.chat.postAs({ staff: otherStaff }, harborThread, "On it").nudge);
    await waitFor(() => {
      expect(inboxRows()[0]).toEqual(["Summit Family Dealerships", "Active", "Waiting since 10 Dec 2026, 10:00 AM EST", "10 Dec 2026, 10:00 AM EST"]);
    });
    expect(inboxRows()[1]?.[2]).toBe("Answered");
    expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");
    expect(screen.getByText("1 dealership waiting", { selector: "p" })).toBeInTheDocument();
  });

  it("The_inbox_is_read_again_every_minute_while_the_page_is_visible", async () => {
    const { rig } = harborWaiting();
    const timer = manualEvery();
    renderStaffChat(paths.dealers, { every: timer.every });
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");
    });
    await appSettled();
    const inboxReads = () => rig.chat.requests.filter((r) => r.path === "/ops/chat/inbox").length;
    // A dealership writes and its nudge is lost.
    const thread = rig.chat.seedSupport(summit);
    rig.chat.postAs({ user: casey }, thread, "Hello");
    const before = inboxReads();

    const visibility = vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
    act(() => {
      timer.tick();
    });
    await appSettled();
    expect(inboxReads()).toBe(before);

    visibility.mockReturnValue("visible");
    act(() => {
      timer.tick();
    });
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 2 dealerships waiting");
    });
    expect(inboxReads()).toBe(before + 1);
    visibility.mockRestore();
  });

  it("Nothing_is_read_on_the_timer_under_view_as", async () => {
    const { rig } = harborWaiting();
    const timer = manualEvery();
    renderStaffChat("/view-as/not-a-dealer/overview", { every: timer.every });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    await appSettled();
    expect(timer.count()).toBe(0);
    act(() => {
      timer.tick();
    });
    await appSettled();
    expect(rig.chat.requests.filter((r) => r.path.startsWith("/ops/chat") || r.path.includes("/chat/"))).toEqual([]);
  });

  it("A_missed_support_nudge_is_caught_up_on_reconnect", async () => {
    const { rig } = harborWaiting();
    renderStaffChat(paths.staffChat.inbox);
    await waitFor(() => {
      expect(rowDealers()).toEqual(["Harbor Motors"]);
    });
    const announcer = screen.getByTestId("reconnecting-announcer");
    expect(announcer).toBeEmptyDOMElement();
    expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();

    act(() => {
      fakeRealtime().drop();
    });
    const region = await screen.findByRole("region", { name: "Connection" });
    expect(region).toHaveTextContent(reconnectLine);
    expect(announcer).toHaveTextContent(reconnectLine);
    expect(await axe(document.body)).toHaveNoViolations();

    // Written while the connection is down: no nudge reaches the page.
    const thread = rig.chat.seedSupport(summit);
    rig.chat.postAs({ user: casey }, thread, "Anyone there?");
    await appSettled();
    expect(rowDealers()).toEqual(["Harbor Motors"]);

    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    await waitFor(() => {
      expect(rowDealers()).toEqual(["Harbor Motors", "Summit Family Dealerships"]);
    });
    expect(chatLink()).toHaveAccessibleName("Dealer chat 2 dealerships waiting");
    await waitFor(() => {
      expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();
    });
    expect(announcer).toBeEmptyDOMElement();
  });

  it("The_reconnecting_line_shows_on_the_chat_pages_only", async () => {
    harborWaiting();
    const app = renderStaffChat(paths.dealers);
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    act(() => {
      fakeRealtime().drop();
    });
    await appSettled();
    expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();
    expect(screen.queryByTestId("reconnecting-announcer")).not.toBeInTheDocument();

    await userEvent.setup().click(chatLink());
    expect(await screen.findByRole("region", { name: "Connection" })).toHaveTextContent(reconnectLine);
    expect(app.location()).toBe("/chats");
    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
  });

  it("Replying_clears_waiting", async () => {
    const { rig, thread } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    expect(await screen.findByRole("heading", { level: 1, name: "Harbor Motors" })).toBeInTheDocument();
    expect(await screen.findByText("Who do we talk to about a paid contract?")).toBeInTheDocument();
    expect(await screen.findByText("Waiting since 9 Dec 2026, 2:47 PM EST")).toBeInTheDocument();
    expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");
    expect(chatLink()).toHaveAttribute("aria-current", "true");
    expect(document.title).toBe("Harbor Motors · Dealer chat · DealerDynamo");

    // Opening the conversation marks nothing: the team still owes an answer.
    await appSettled();
    expect(rig.chat.requests.filter((r) => r.method !== "GET")).toEqual([]);
    expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");

    const user = userEvent.setup();
    await user.type(screen.getByRole("textbox", { name: "Message" }), "We will send the paid contract this week.");
    await user.click(screen.getByRole("button", { name: "Send" }));
    expect(await screen.findByText("We will send the paid contract this week.")).toBeInTheDocument();
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat");
    });
    expect(screen.queryByText(/Waiting since/)).not.toBeInTheDocument();
    expect(rig.chat.messages(thread).map((m) => m.staffSubject)).toEqual([null, staffMe]);

    await user.click(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "Dealer chat" }));
    await waitFor(() => {
      expect(inboxRows()).toEqual([["Harbor Motors", "Trial", "Answered", "10 Dec 2026, 10:00 AM EST"]]);
    });
    expect(screen.getByText("No dealerships waiting", { selector: "p" })).toBeInTheDocument();
  });

  it("Reopening_a_conversation_from_the_inbox_announces_nothing_already_there", async () => {
    const { rig, thread } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    expect(await screen.findByText("Who do we talk to about a paid contract?")).toBeInTheDocument();
    await appSettled();
    const user = userEvent.setup();
    await user.click(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "Dealer chat" }));
    await waitFor(() => {
      expect(rowDealers()).toEqual(["Harbor Motors"]);
    });
    rig.chat.deliver(rig.chat.postAs({ user: jordan }, thread, "Any news?").nudge);
    await waitFor(() => {
      expect(inboxRows()[0]?.[3]).toBe("10 Dec 2026, 10:00 AM EST");
    });

    // Back to the conversation (still in the cache without the new message): its first read brings it, and says nothing of it.
    await user.click(within(inboxTable()).getByRole("link", { name: "Harbor Motors" }));
    expect(await screen.findByText("Any news?")).toBeInTheDocument();
    await appSettled();
    expect(screen.getByTestId("chat-arrivals")).toBeEmptyDOMElement();
  });

  it("Staff_messages_show_the_address_and_you", async () => {
    const rig = staffChat(dealers, { users });
    rig.chat.seedSupport(harbor, [
      fromUser(jordan, "Our trial ends soon.", "2026-12-09T15:05:00Z"),
      fromStaff(otherStaff, "We can help with that here.", "2026-12-09T16:30:00Z"),
      fromStaff(removedStaff, "An older reply.", "2026-12-09T17:00:00Z"),
      fromStaff(staffMe, "Thanks, we will follow up.", "2026-12-09T18:00:00Z"),
    ]);
    renderStaffChat(paths.staffChat.dealer(harbor));
    expect(await screen.findByText("Our trial ends soon.")).toBeInTheDocument();
    const messages = within(screen.getByRole("log", { name: "Messages" })).getAllByRole("listitem");
    expect(messages.map((m) => m.querySelector("span")?.textContent)).toEqual([
      "Jordan Reyes",
      otherStaffAddress,
      "DealerDynamo staff",
      "You",
    ]);
    expect(screen.getByText("The dealership sees every staff reply as from DealerDynamo support.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open the dealer's page" })).toHaveAttribute("href", `/dealers/${harbor}`);
    expect(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "Dealer chat" })).toHaveAttribute("href", "/chats");
    expect(screen.getByText("Trial until 31 Dec 2026")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_closed_dealer_has_no_text_box", async () => {
    const rig = staffChat(dealers, { users });
    rig.chat.seedSupport(bayside, [fromUser(taylor, "Please close our account.", "2026-11-28T14:30:00Z")]);
    renderStaffChat(paths.staffChat.dealer(bayside));
    expect(await screen.findByText("Please close our account.")).toBeInTheDocument();
    expect(await screen.findByText(closedLine)).toBeInTheDocument();
    expect(screen.queryByRole("textbox", { name: "Message" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
    expect(screen.getByText("Closed", { selector: "span" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_reply_racing_a_closing_dealer_keeps_the_text", async () => {
    const { rig, thread } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    const box = await screen.findByRole("textbox", { name: "Message" });
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");
    });
    const user = userEvent.setup();
    await user.type(box, "Sending the contract now.");
    // Someone else closes the dealer before the reply is sent.
    rig.setStatus(harbor, "Closed");
    await user.click(screen.getByRole("button", { name: "Send" }));

    await waitFor(() => {
      expect(screen.getByRole("textbox", { name: "Message" })).toHaveAttribute("readonly");
    });
    expect(screen.getByRole("textbox", { name: "Message" })).toHaveValue("Sending the contract now.");
    expect(screen.getAllByText(closedLine).length).toBeGreaterThan(0);
    expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
    expect(rig.chat.messages(thread)).toHaveLength(1);
    // The page reads the dealer and the inbox again once: the header and the menu say Closed and no longer waiting.
    expect(await screen.findByText("Closed", { selector: "span" })).toBeInTheDocument();
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat");
    });
    expect(screen.queryByText(/Waiting since/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_dealer_reopened_during_the_visit_can_be_written_to_again", async () => {
    const { rig, thread } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Sending the contract now.");
    rig.setStatus(harbor, "Closed");
    await user.click(screen.getByRole("button", { name: "Send" }));
    await waitFor(() => {
      expect(screen.getByRole("textbox", { name: "Message" })).toHaveAttribute("readonly");
    });
    await appSettled();

    // Reopened; the next read of the conversation says it is open again: the page's word wins over the refused send.
    rig.setStatus(harbor, "Active");
    rig.chat.deliver(rig.chat.postAs({ user: jordan }, thread, "We are open again.").nudge);
    expect(await screen.findByText("We are open again.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByRole("textbox", { name: "Message" })).not.toHaveAttribute("readonly");
    });
    expect(screen.getByRole("textbox", { name: "Message" })).toHaveValue("Sending the contract now.");
    // Nothing says the dealer is closed any more, on screen or in the polite region (emptied once writing is allowed again).
    expect(screen.queryAllByText(closedLine)).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Send" }));
    expect(await screen.findByText("Sending the contract now.", { selector: "li p" })).toBeInTheDocument();
    expect(rig.chat.messages(thread).map((m) => m.body)).toEqual(["Who do we talk to about a paid contract?", "We are open again.", "Sending the contract now."]);
  });

  it("A_refused_reply_stays_closed_while_the_re_read_is_on_its_way", async () => {
    const { rig, thread } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Sending the contract now.");
    await appSettled();
    // The conversation still says open (closed: false) until the re-read after the refusal answers, and that read is held.
    const held = rig.chat.hold("GET", `/ops/tenants/${harbor}/chat/messages`);
    rig.setStatus(harbor, "Closed");
    await user.click(screen.getByRole("button", { name: "Send" }));
    await held.arrived;
    await act(async () => {
      await Promise.resolve();
    });
    // The refusal is the last word until a read made after it says otherwise.
    expect(screen.getByRole("textbox", { name: "Message" })).toHaveAttribute("readonly");
    expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
    expect(screen.getAllByText(closedLine, { selector: ":not([aria-live])" }).length).toBeGreaterThan(0);
    held.release();
    await appSettled();
    expect(screen.getByRole("textbox", { name: "Message" })).toHaveAttribute("readonly");
    expect(rig.chat.messages(thread)).toHaveLength(1);
  });

  it("A_refused_reply_stays_closed_when_the_re_read_fails", async () => {
    const { rig } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Sending the contract now.");
    await appSettled();
    rig.setStatus(harbor, "Closed");
    // Every later read fails: the cached conversation (closed: false, from before the refusal) is all the page has.
    server.use(http.get(`/ops/tenants/${harbor}/chat/messages`, () => problemResponse(503, "server-error", "The request failed.")));
    await user.click(screen.getByRole("button", { name: "Send" }));
    await waitFor(() => {
      expect(screen.getByRole("textbox", { name: "Message" })).toHaveAttribute("readonly");
    });
    await appSettled();
    expect(screen.getByRole("textbox", { name: "Message" })).toHaveAttribute("readonly");
    expect(screen.queryByRole("button", { name: "Send" })).not.toBeInTheDocument();
    expect(screen.getAllByText(closedLine, { selector: ":not([aria-live])" }).length).toBeGreaterThan(0);
  });

  it("Closing_again_in_the_same_visit_is_announced_again", async () => {
    const { rig, thread } = harborWaiting();
    renderStaffChat(paths.staffChat.dealer(harbor));
    const polite = () => document.querySelectorAll("[aria-live='polite']");
    const politeSays = (text: string) => [...polite()].filter((el) => el.textContent === text).length;
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Sending the contract now.");
    rig.setStatus(harbor, "Closed");
    await user.click(screen.getByRole("button", { name: "Send" }));
    await waitFor(() => {
      expect(politeSays(closedLine)).toBe(1);
    });
    await appSettled();

    // Reopened: writing is allowed again, and the polite region is emptied.
    rig.setStatus(harbor, "Active");
    rig.chat.deliver(rig.chat.postAs({ user: jordan }, thread, "We are open again.").nudge);
    await waitFor(() => {
      expect(screen.getByRole("textbox", { name: "Message" })).not.toHaveAttribute("readonly");
    });
    expect(politeSays(closedLine)).toBe(0);

    // Closed a second time in the same visit: said once again.
    rig.setStatus(harbor, "Closed");
    await user.click(screen.getByRole("button", { name: "Send" }));
    await waitFor(() => {
      expect(politeSays(closedLine)).toBe(1);
    });
    await appSettled();
    expect(politeSays(closedLine)).toBe(1);
    expect(rig.chat.messages(thread).map((m) => m.body)).toEqual(["Who do we talk to about a paid contract?", "We are open again."]);
  });

  it("A_dealer_that_is_not_waiting_shows_no_waiting_line_while_others_wait", async () => {
    const rig = staffChat(dealers, { users });
    rig.chat.seedSupport(harbor, [fromUser(jordan, "Question", "2026-12-09T19:47:00Z")]);
    rig.chat.seedSupport(ridgeline, [fromUser(robin, "Question", "2026-12-01T21:05:00Z")]);
    rig.chat.seedSupport(lakeside, [fromUser(sky, "Question", "2026-12-09T15:00:00Z"), fromStaff(otherStaff, "Answer", "2026-12-10T14:00:00Z")]);
    renderStaffChat(paths.staffChat.dealer(lakeside));
    expect(await screen.findByText("Answer")).toBeInTheDocument();
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 2 dealerships waiting");
    });
    await appSettled();
    expect(screen.queryByText(/Waiting since/)).not.toBeInTheDocument();
  });

  it("A_support_nudge_for_another_dealer_reads_nothing_of_this_conversation", async () => {
    const rig = staffChat(dealers, { users });
    rig.chat.seedSupport(harbor, [fromUser(jordan, "Question", "2026-12-09T19:47:00Z")]);
    const other = rig.chat.seedSupport(lakeside, [fromUser(sky, "One", "2026-12-09T15:00:00Z"), fromUser(sky, "Two", "2026-12-09T15:01:00Z")]);
    renderStaffChat(paths.staffChat.dealer(harbor));
    expect(await screen.findByText("Question")).toBeInTheDocument();
    await appSettled();
    const requests = recordRequests();
    // Lakeside's third message (seq 3, above anything held here): only the inbox is read again.
    rig.chat.deliver(rig.chat.postAs({ user: sky }, other, "Three").nudge);
    await appSettled();
    requests.stop();
    expect(requests.seen.filter((r) => r.path.includes("/chat/messages"))).toEqual([]);
    expect(requests.seen.map((r) => `${r.method} ${r.path}`)).toContain("GET /ops/chat/inbox");
  });

  it("Starting_a_conversation_from_the_dealer_page", async () => {
    const rig = staffChat(dealers, { users });
    const app = renderStaffChat(`/dealers/${summit}/texting`);
    expect(await screen.findByRole("heading", { level: 1, name: "Summit Family Dealerships" })).toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByRole("link", { name: "Open chat, Summit Family Dealerships" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Summit Family Dealerships" })).toBeInTheDocument();
    expect(app.location()).toBe(`/chats/${summit}`);
    expect(await screen.findByText(emptyLine)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    await user.type(screen.getByRole("textbox", { name: "Message" }), "Hello from DealerDynamo.{Enter}");
    expect(await screen.findByText("Hello from DealerDynamo.")).toBeInTheDocument();
    expect(screen.getByText("You")).toBeInTheDocument();
    expect(rig.chat.messages(rig.chat.seedSupport(summit)).map((m) => m.staffSubject)).toEqual([staffMe]);

    await user.click(chatLink());
    await waitFor(() => {
      expect(inboxRows()).toEqual([["Summit Family Dealerships", "Active", "Answered", "10 Dec 2026, 10:00 AM EST"]]);
    });
  });

  it("A_closed_dealer_page_still_offers_open_chat", async () => {
    staffChat(dealers, { users });
    renderStaffChat(`/dealers/${bayside}/texting`);
    expect(await screen.findByRole("heading", { level: 1, name: "Bayside Auto Group" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open chat, Bayside Auto Group" })).toHaveAttribute("href", `/chats/${bayside}`);
    expect(screen.queryByRole("button", { name: /View as dealer admin/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Change status/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("An_empty_inbox_says_so", async () => {
    staffChat(dealers, { users });
    renderStaffChat(paths.staffChat.inbox);
    expect(await screen.findByRole("heading", { name: "No dealer has written yet" })).toBeInTheDocument();
    expect(
      screen.getByText(
        "A dealership appears here once it writes to support or you write to it. To start a conversation, open the dealer from Dealers and choose Open chat.",
      ),
    ).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Go to Dealers" })).toHaveAttribute("href", "/dealers");
    expect(screen.getByText("No dealerships waiting", { selector: "p" })).toBeInTheDocument();
    expect(chatLink()).toHaveAccessibleName("Dealer chat");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("An_inbox_that_cannot_be_loaded_says_so_and_offers_try_again", async () => {
    const { rig } = harborWaiting();
    let fail = true;
    server.use(http.get("/ops/chat/inbox", () => (fail ? problemResponse(500, "server-error", "The request failed.") : undefined)));
    renderStaffChat(paths.staffChat.inbox);
    expect(await screen.findByRole("heading", { name: "The conversations could not be loaded" })).toBeInTheDocument();
    // The menu shows no count, and no error of its own.
    expect(chatLink()).toHaveAccessibleName("Dealer chat");
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await userEvent.setup().click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => {
      expect(rowDealers()).toEqual(["Harbor Motors"]);
    });
    expect(rig.chat.requests.some((r) => r.path === "/ops/chat/inbox")).toBe(true);
  });

  it("The_menu_count_shows_nothing_while_loading_or_failed", async () => {
    const { rig } = harborWaiting();
    const held = rig.chat.hold("GET", "/ops/chat/inbox");
    const app = renderStaffChat(paths.dealers);
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    await held.arrived;
    expect(chatLink()).toHaveAccessibleName("Dealer chat");
    held.release();
    await waitFor(() => {
      expect(chatLink()).toHaveAccessibleName("Dealer chat 1 dealership waiting");
    });
    app.unmount();

    server.use(http.get("/ops/chat/inbox", () => problemResponse(500, "server-error", "The request failed.")));
    renderStaffChat(paths.dealers);
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    await appSettled();
    expect(chatLink()).toHaveAccessibleName("Dealer chat");
    expect(within(menu()).queryByRole("alert")).not.toBeInTheDocument();
  });

  it("An_unknown_dealer_is_not_found", async () => {
    const rig = staffChat(dealers, { users });
    renderStaffChat(paths.staffChat.dealer(unknown));
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    await appSettled();
    expect(rig.chat.requests.filter((r) => r.path.startsWith("/ops/tenants"))).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("An_address_that_is_not_a_dealer_id_is_not_found_without_a_request", async () => {
    staffChat(dealers, { users });
    const requests = recordRequests();
    renderStaffChat("/chats/not-a-dealer");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    await appSettled();
    requests.stop();
    expect(requests.seen.filter((r) => r.path.startsWith("/ops/tenants"))).toEqual([]);
  });

  it("A_suspended_dealer_says_replies_wait_for_reactivation", async () => {
    const rig = staffChat(dealers, { users });
    rig.chat.seedSupport(ridgeline, [fromUser(robin, "Are we suspended?", "2026-12-01T21:05:00Z")]);
    renderStaffChat(paths.staffChat.dealer(ridgeline));
    expect(await screen.findByText("Are we suspended?")).toBeInTheDocument();
    expect(screen.getByText("This dealer is suspended")).toBeInTheDocument();
    expect(
      screen.getByText("Its users cannot sign in while it is suspended, so they will see your replies only once it is reactivated."),
    ).toBeInTheDocument();
    // Staff can still write.
    expect(screen.getByRole("textbox", { name: "Message" })).not.toHaveAttribute("readonly");
    expect(screen.getByRole("button", { name: "Send" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Staff_pages_call_no_dealership_chat_path_and_no_view_as_header", async () => {
    const { rig, thread } = harborWaiting();
    const requests = recordRequests();
    renderStaffChat(paths.staffChat.inbox);
    const user = userEvent.setup();
    await user.click(await screen.findByRole("link", { name: "Harbor Motors" }));
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Reply{Enter}");
    expect(await screen.findByText("Reply")).toBeInTheDocument();
    rig.chat.deliver(rig.chat.postAs({ user: jordan }, thread, "Thanks").nudge);
    expect(await screen.findByText("Thanks")).toBeInTheDocument();
    await appSettled();
    requests.stop();
    const chat = requests.seen.filter((r) => r.path.includes("/chat"));
    expect(chat.map((r) => `${r.method} ${r.path.replace(harbor, "{id}")}`)).toEqual(
      expect.arrayContaining(["GET /ops/chat/inbox", "GET /ops/tenants/{id}/chat/messages", "POST /ops/tenants/{id}/chat/messages"]),
    );
    expect(chat.every((r) => r.path.startsWith("/ops/"))).toBe(true);
    expect(requests.seen.filter((r) => r.impersonation)).toEqual([]);
  });

  it("Nothing_of_dealer_chat_runs_on_other_staff_pages_beyond_the_menu_count", async () => {
    const { rig, thread } = harborWaiting();
    const requests = recordRequests();
    renderStaffChat(paths.dealers);
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    await appSettled();
    const chatRequests = () => requests.seen.filter((r) => r.path.includes("/chat")).map((r) => `${r.method} ${r.path}`);
    expect(chatRequests()).toEqual(["GET /ops/chat/inbox"]);
    // A nudge re-reads the count only: no conversation is read.
    rig.chat.deliver(rig.chat.postAs({ user: jordan }, thread, "Hello?").nudge);
    await appSettled();
    requests.stop();
    expect(chatRequests()).toEqual(["GET /ops/chat/inbox", "GET /ops/chat/inbox"]);
    expect(screen.queryByTestId("reconnecting-announcer")).not.toBeInTheDocument();
  });
});

describe("staff dealer chat: guards", () => {
  it("A_dealership_user_never_reaches_staff_chat", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    const requests = recordRequests();
    for (const start of [paths.staffChat.inbox, paths.staffChat.dealer(harbor)]) {
      const app = renderApp(start);
      expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
      expect(app.location()).toBe("/chat");
      expect(within(menu()).queryByRole("link", { name: /Dealer chat/ })).not.toBeInTheDocument();
      await appSettled();
      app.unmount();
    }
    requests.stop();
    expect(requests.seen.filter((r) => r.path.startsWith("/ops/") && r.path !== "/ops/me")).toEqual([]);
    expect(requests.seen.some((r) => r.path.startsWith("/api/chat"))).toBe(true);
  });
});
