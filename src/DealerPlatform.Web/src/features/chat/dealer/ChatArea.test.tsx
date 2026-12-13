import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { useNavigate } from "react-router";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import shellStyles from "../../../app/Shell.module.css";
import { casey, dealerChat, drew, me, morgan, people, renderDealerChat, riley } from "../../../test/dealerChat";
import { expectNoChatRequests } from "../../../test/chatSilence";
import { fakeAccountServer, fakeEmail, fakeMe } from "../../../test/fakeAccount";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { fakeAdminServer } from "../../../test/fixtures/admin";
import { fakeChatServer, fakeUserId, type SeedMessage } from "../../../test/fixtures/chat";
import { sessionChannelName } from "../../../app/AuthProvider";
import { problemResponse } from "../../../test/handlers";
import { renderApp } from "../../../test/renderApp";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";

const avery = fakeUserId(7);
const pat = fakeUserId(6);
const from = (user: string, body: string): SeedMessage => ({ from: { user }, body });

const menu = () => screen.getByRole("navigation", { name: "Main menu" });
const menuLinks = () => within(menu()).getAllByRole("link").map((link) => link.textContent);
const shellArrivals = () => screen.getByTestId("chat-area-arrivals");
const colleagueRows = () =>
  within(screen.getByRole("list", { name: "Your colleagues" }))
    .getAllByRole("link")
    .map((link) => link.textContent);
const colleagueReads = (requests: { method: string; path: string }[]) => requests.filter((r) => r.method === "GET" && r.path === "/api/chat/colleagues").length;
const reconnectLine = "Reconnecting. New messages may be delayed.";
const staffSubject = "11111111-1111-4111-8111-111111111111";

/** Test-only navigation that leaves focus where it is (as Back, Forward or an address typed would). */
function navigator() {
  const to: { go: (path: string) => void } = { go: () => undefined };
  function Navigator() {
    const navigate = useNavigate();
    to.go = (path) => void navigate(path);
    return null;
  }
  return {
    element: <Navigator />,
    go: (path: string) => {
      to.go(path);
    },
  };
}

describe("the dealership's chat area: arriving", () => {
  it("A_non_administrator_lands_on_chat", async () => {
    for (const start of ["/", "/welcome", "/chat"]) {
      const rig = dealerChat();
      const app = renderDealerChat(start, rig);
      expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
      expect(app.location()).toBe("/chat");
      await waitFor(() => {
        expect(document.title).toBe("Colleagues · DealerDynamo");
      });
      // The dealership's name and "Chat"; the menu without Administration; who is signed in and Sign out.
      expect(screen.getByText("Example Motors").closest("p")).toHaveTextContent("Example Motors Chat");
      await waitFor(() => {
        expect(menuLinks()).toEqual(["Colleagues", "DealerDynamo support"]);
      });
      expect(within(menu()).getByRole("link", { name: "Colleagues" })).toHaveAttribute("aria-current", "page");
      expect(screen.getByText(fakeEmail.dealerUser).closest("p")).toHaveTextContent(`Signed in as ${fakeEmail.dealerUser}`);
      expect(screen.getByRole("button", { name: "Sign out" })).toBeInTheDocument();
      expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();
      expect(screen.getByTestId("reconnecting-announcer")).toBeEmptyDOMElement();
      expect(await axe(document.body)).toHaveNoViolations();
      app.unmount();
    }
  });

  it("A_dealership_user_never_calls_ops_endpoints", async () => {
    const rig = dealerChat();
    const forbidden: string[] = [];
    server.use(
      http.all("/ops/*", ({ request }) => {
        const path = new URL(request.url).pathname;
        if (path === "/ops/me") return undefined;
        forbidden.push(`${request.method} ${path}`);
        return HttpResponse.json({ items: [] });
      }),
    );
    renderDealerChat("/chat/support", rig);
    expect(await screen.findByRole("heading", { level: 1, name: "DealerDynamo support" })).toBeInTheDocument();
    await appSettled();
    expect(forbidden).toEqual([]);
  });

  it("An_administrator_reaches_chat_from_the_menu_and_can_go_back", async () => {
    const rig = dealerChat({ admin: true });
    rig.chat.seedDirect(morgan, [from(morgan, "Hello")]);
    const area = fakeAdminServer({ tenantId: fakeMe.tenantId, caller: "dealerAdmin", name: "Example Motors" });
    server.use(...area.handlers);
    const app = renderDealerChat(paths.admin.overview, rig);
    expect(await screen.findByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    const chat = await within(menu()).findByRole("link", { name: "Chat 1 unread" });
    expect(chat).toHaveAttribute("href", "/chat");
    expect(await axe(document.body)).toHaveNoViolations();

    const user = userEvent.setup();
    await user.click(chat);
    const heading = await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    expect(app.location()).toBe("/chat");
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(await within(menu()).findByRole("link", { name: "Colleagues 1 unread" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(within(menu()).getByRole("link", { name: "Administration" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    expect(app.location()).toBe("/admin");
    // One status heartbeat for the whole visit: moving between the areas does not start another.
    await appSettled();
    expect(rig.chat.presenceCalls).toEqual(["active"]);
  });

  it("An_administrator_on_admin_also_shows_as_present", async () => {
    const rig = dealerChat({ admin: true });
    const area = fakeAdminServer({ tenantId: fakeMe.tenantId, caller: "dealerAdmin", name: "Example Motors" });
    server.use(...area.handlers);
    renderDealerChat(paths.admin.usage, rig);
    expect(await screen.findByRole("heading", { level: 1, name: "Usage" })).toBeInTheDocument();
    await appSettled();
    expect(rig.chat.presenceCalls).toEqual(["active"]);
    rig.clock.advance(60_000);
    await appSettled();
    expect(rig.chat.presenceCalls).toEqual(["active", "active"]);
  });

  it("Staff_typing_chat_are_sent_to_the_staff_console", async () => {
    // No chat handler: any chat request would fail the test.
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    for (const start of [paths.chat.home, paths.chat.support, paths.chat.colleague(morgan)]) {
      const app = renderApp(start);
      expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
      expect(app.location()).toBe("/dealers");
      await appSettled();
      app.unmount();
    }
    expectNoChatRequests();
  });

  it("A_suspended_dealership_sees_the_access_denied_page", async () => {
    const rig = dealerChat();
    renderDealerChat("/chat", rig);
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    await appSettled();
    // Suspended meanwhile: every dealership request is refused.
    rig.account.state.refused = true;
    server.use(http.all("/api/chat/*", () => problemResponse(403, "tenant-access-denied", "Access denied.")));
    act(() => {
      fakeRealtime().emit("presence", { userId: morgan });
    });
    expect(await screen.findByRole("heading", { level: 1, name: "You cannot use this page" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign out" })).toBeInTheDocument();
    expect(screen.queryByRole("navigation", { name: "Main menu" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("An_unknown_address_in_the_area_gets_the_not_found_page_inside_it", async () => {
    const rig = dealerChat();
    for (const start of ["/chat/nothing-here", "/chat/colleagues/not-an-id"]) {
      const app = renderDealerChat(start, rig);
      expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
      expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
      expect(await axe(document.body)).toHaveNoViolations();
      app.unmount();
    }
    expect(rig.chat.requests.filter((r) => r.path.startsWith("/api/chat/direct"))).toEqual([]);
  });
});

describe("the dealership's chat area: colleagues", () => {
  it("Colleagues_are_ordered_unread_then_status_then_name", async () => {
    const rig = dealerChat({
      users: [
        ...people,
        { userId: avery, displayName: "Avery Kim", status: "Away" },
        { userId: pat, displayName: "Pat Turner", active: false },
      ],
    });
    rig.chat.seedDirect(morgan, [from(morgan, "One"), from(morgan, "Two")]);
    rig.chat.seedDirect(drew, [from(drew, "Three")]);
    rig.chat.seedDirect(pat, [from(pat, "Bye")]);
    renderDealerChat("/chat", rig);
    expect(await screen.findByRole("list", { name: "Your colleagues" })).toBeInTheDocument();
    const order = () => colleagueRows().map((row) => row.split(/Online|Away|Offline|No longer active/)[0]);
    expect(order()).toEqual(["Morgan Lee", "Drew Santos", "Casey Nguyen", "Riley Patel", "Avery Kim", "Pat Turner"]);
    expect(colleagueRows()[0]).toContain("2 unread");
    expect(colleagueRows()[5]).toContain("No longer active");
    expect(await axe(document.body)).toHaveNoViolations();

    // A status change is nudged: the list is read again.
    rig.chat.setPresence(riley, "Offline");
    act(() => {
      fakeRealtime().emit("presence", { userId: riley });
    });
    await waitFor(() => {
      expect(order()).toEqual(["Morgan Lee", "Drew Santos", "Casey Nguyen", "Avery Kim", "Riley Patel", "Pat Turner"]);
    });

    // A status that lapses is not nudged: the list is read again every minute (once for the whole area).
    await appSettled();
    const before = colleagueReads(rig.chat.requests);
    rig.chat.setPresence(casey, "Offline");
    rig.clock.advance(59_999);
    await appSettled();
    expect(colleagueReads(rig.chat.requests)).toBe(before);
    rig.clock.advance(1);
    await waitFor(() => {
      expect(order()).toEqual(["Morgan Lee", "Drew Santos", "Avery Kim", "Casey Nguyen", "Riley Patel", "Pat Turner"]);
    });
    await appSettled();
    expect(colleagueReads(rig.chat.requests)).toBe(before + 1);
  });

  it("Nobody_else_yet_is_said_plainly", async () => {
    const rig = dealerChat({ users: [people[0] ?? { userId: me, displayName: "Me" }] });
    renderDealerChat("/chat", rig);
    expect(await screen.findByRole("heading", { level: 2, name: "Nobody else at your dealership can chat yet" })).toBeInTheDocument();
    expect(screen.getByText("Colleagues appear here once they have accounts.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Colleagues_that_could_not_be_loaded_offer_to_try_again", async () => {
    const rig = dealerChat();
    let fail = true;
    server.use(http.get("/api/chat/colleagues", () => (fail ? HttpResponse.json({ title: "x" }, { status: 503 }) : undefined)));
    renderDealerChat("/chat", rig);
    const alert = await screen.findByRole("alert", {}, { timeout: 5000 });
    expect(alert).toHaveTextContent("Your colleagues could not be loaded");
    // A server error is not blamed on the connection.
    expect(alert).toHaveTextContent("This is a problem on our side. Try again in a moment.");
    expect(alert).not.toHaveTextContent("Check your connection");
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await userEvent.setup().click(within(alert).getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("list", { name: "Your colleagues" })).toBeInTheDocument();
  });

  it("Colleagues_that_could_not_be_reached_say_to_check_the_connection", async () => {
    const rig = dealerChat();
    server.use(http.get("/api/chat/colleagues", () => HttpResponse.error()));
    renderDealerChat("/chat", rig);
    const alert = await screen.findByRole("alert", {}, { timeout: 5000 });
    expect(alert).toHaveTextContent("Your colleagues could not be loaded");
    expect(alert).toHaveTextContent("Check your connection and try again.");
  });

  it("Colleagues_say_they_are_loading", async () => {
    const rig = dealerChat();
    const held = rig.chat.hold("GET", "/api/chat/colleagues");
    renderDealerChat("/chat", rig);
    await held.arrived;
    expect(await screen.findByRole("status", { name: "Loading your colleagues" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await screen.findByRole("list", { name: "Your colleagues" })).toBeInTheDocument();
  });
});

describe("the dealership's chat area: conversations", () => {
  it("A_colleague_s_conversation_opens_by_user_id_only", async () => {
    const rig = dealerChat();
    renderDealerChat("/chat", rig);
    const user = userEvent.setup();
    const held = rig.chat.hold("PUT", `/api/chat/direct/${morgan}`);
    await user.click(await screen.findByRole("link", { name: /^Morgan Lee/ }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Morgan Lee" });
    await held.arrived;
    expect(screen.getByRole("status", { name: "Opening your conversation" })).toBeInTheDocument();
    expect(screen.getByText("Away")).toBeInTheDocument();
    expect(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "Colleagues" })).toHaveAttribute("href", "/chat");
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await screen.findByRole("textbox", { name: "Message" })).toBeInTheDocument();
    expect(await screen.findByText("No messages yet.")).toBeInTheDocument();
    await waitFor(() => {
      expect(document.title).toBe("Morgan Lee · DealerDynamo");
    });
    expect(window.location.pathname).not.toContain("thread");
    expect(rig.chat.requests.filter((r) => r.method === "PUT" && r.path.startsWith("/api/chat/direct"))).toHaveLength(1);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_conversation_that_could_not_be_opened_offers_to_try_again", async () => {
    const rig = dealerChat();
    rig.chat.failNext("PUT", `/api/chat/direct/${morgan}`, 503);
    renderDealerChat(paths.chat.colleague(morgan), rig);
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Your conversation could not be opened");
    expect(alert).toHaveTextContent("This is a problem on our side. Try again in a moment.");
    expect(await axe(document.body)).toHaveNoViolations();
    await userEvent.setup().click(within(alert).getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("textbox", { name: "Message" })).toBeInTheDocument();
  });

  it("Someone_not_among_the_colleagues_is_not_found_and_nothing_is_opened", async () => {
    const rig = dealerChat();
    const stranger = fakeUserId(99);
    renderDealerChat(paths.chat.colleague(stranger), rig);
    expect(await screen.findByRole("heading", { level: 1, name: "This colleague was not found" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Back to your colleagues" })).toHaveAttribute("href", "/chat");
    expect(await axe(document.body)).toHaveNoViolations();
    await appSettled();
    // The list was read again once before deciding; nothing was asked to open.
    expect(colleagueReads(rig.chat.requests)).toBe(2);
    expect(rig.chat.requests.filter((r) => r.path.startsWith("/api/chat/direct"))).toEqual([]);
  });

  it("A_disabled_colleague_conversation_is_read_only", async () => {
    const rig = dealerChat({ users: [...people, { userId: pat, displayName: "Pat Turner", active: false }] });
    rig.chat.seedDirect(pat, [from(pat, "My last day"), { from: { user: me }, body: "Good luck" }]);
    renderDealerChat("/chat", rig);
    await userEvent.setup().click(await screen.findByRole("link", { name: /^Pat Turner/ }));
    expect(await screen.findByRole("heading", { level: 1, name: "Pat Turner" })).toBeInTheDocument();
    expect(await screen.findByText("My last day")).toBeInTheDocument();
    expect(screen.getByText("No longer active")).toBeInTheDocument();
    expect(
      screen.getByText("Pat Turner is no longer active at your dealership. You can read your conversation but not send new messages."),
    ).toBeInTheDocument();
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await appSettled();
    expect(rig.chat.requests.filter((r) => r.path.startsWith("/api/chat/direct"))).toEqual([]);
  });

  it("A_colleague_who_left_while_opening_is_shown_read_only", async () => {
    const rig = dealerChat();
    rig.chat.seedDirect(morgan, [from(morgan, "Last words")]);
    renderDealerChat("/chat", rig);
    const link = await screen.findByRole("link", { name: /^Morgan Lee/ });
    // Disabled after the list was read: the open is refused 409, the list is read again and the conversation is read only.
    rig.chat.setActive(morgan, false);
    await userEvent.setup().click(link);
    expect(await screen.findByText("Last words")).toBeInTheDocument();
    expect(await screen.findByText(/Morgan Lee is no longer active at your dealership/)).toBeInTheDocument();
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
  });

  it("Text_typed_for_one_colleague_is_not_carried_to_another", async () => {
    const rig = dealerChat();
    renderDealerChat(paths.chat.colleague(morgan), rig);
    const user = userEvent.setup();
    const box = await screen.findByRole("textbox", { name: "Message" });
    await user.type(box, "For Morgan only");
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await user.click(await screen.findByRole("link", { name: /^Drew Santos/ }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Drew Santos" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(await screen.findByRole("textbox", { name: "Message" })).toHaveValue("");
    // And back: nothing kept for Morgan either.
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await user.click(await screen.findByRole("link", { name: /^Morgan Lee/ }));
    const back = await screen.findByRole("heading", { level: 1, name: "Morgan Lee" });
    await waitFor(() => {
      expect(back).toHaveFocus();
    });
    expect(await screen.findByRole("textbox", { name: "Message" })).toHaveValue("");
  });

  it("A_send_that_fails_after_leaving_is_kept_for_the_return_with_its_id", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Hi")]);
    const app = renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Hi")).toBeInTheDocument();
    await appSettled();
    // The send is answered only after the person has left, and then refused by a problem on the server.
    let answer: () => void = () => undefined;
    const answered = new Promise<void>((resolve) => {
      answer = resolve;
    });
    const sentIds: unknown[] = [];
    server.use(
      http.post(
        `/api/chat/threads/${thread}/messages`,
        async ({ request }) => {
          sentIds.push(((await request.json()) as { clientMessageId?: unknown }).clientMessageId);
          await answered;
          return problemResponse(500, "server-error", "Something went wrong.");
        },
        { once: true },
      ),
    );
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "About the trade-in");
    await user.keyboard("{Enter}");
    await waitFor(() => {
      expect(sentIds).toHaveLength(1);
    });
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await screen.findByRole("list", { name: "Your colleagues" });
    answer();
    await appSettled();

    // Back: the text, the same "not sent" line, and "Send again" under the same id.
    await user.click(screen.getByRole("link", { name: /^Morgan Lee/ }));
    const box = await screen.findByRole("textbox", { name: "Message" });
    expect(box).toHaveValue("About the trade-in");
    expect(screen.getByText("Your message was not sent because of a problem on our side. Send it again in a moment.", { ignore: "[aria-live]" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    expect(await screen.findByText("About the trade-in", { ignore: "textarea, [aria-live]" })).toBeInTheDocument();
    expect(rig.chat.messages(thread).map((m) => [m.body, m.clientMessageId])).toEqual([
      ["Hi", expect.any(String)],
      ["About the trade-in", sentIds[0]],
    ]);
    await appSettled();
    // Sent: nothing is kept any more.
    expect(app.queryClient.getQueryCache().findAll({ queryKey: ["chat", "unsent"] })).toHaveLength(0);
  });

  /** The next send to `thread` is answered 500 only once `answer()` is called; its client id is recorded. */
  function failLater(thread: string) {
    let answer: () => void = () => undefined;
    const answered = new Promise<void>((resolve) => {
      answer = resolve;
    });
    const ids: unknown[] = [];
    server.use(
      http.post(
        `/api/chat/threads/${thread}/messages`,
        async ({ request }) => {
          ids.push(((await request.json()) as { clientMessageId?: unknown }).clientMessageId);
          await answered;
          return problemResponse(500, "server-error", "Something went wrong.");
        },
        { once: true },
      ),
    );
    return {
      ids,
      answer: () => {
        answer();
      },
    };
  }

  const notSent = "Your message was not sent because of a problem on our side. Send it again in a moment.";

  it("A_send_that_fails_after_the_person_came_back_is_offered_at_once", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Hi")]);
    renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Hi")).toBeInTheDocument();
    await appSettled();
    const first = failLater(thread);
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Message A");
    await user.keyboard("{Enter}");
    await waitFor(() => {
      expect(first.ids).toHaveLength(1);
    });
    // Away and back while A is still on its way; then it fails, with the box empty.
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await user.click(await screen.findByRole("link", { name: /^Morgan Lee/ }));
    const box = await screen.findByRole("textbox", { name: "Message" });
    expect(box).toHaveValue("");
    first.answer();
    await waitFor(() => {
      expect(box).toHaveValue("Message A");
    });
    expect(screen.getByText(notSent, { ignore: "[aria-live]" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    expect(await screen.findByText("Message A", { ignore: "textarea, [aria-live]" })).toBeInTheDocument();
    expect(rig.chat.messages(thread).at(-1)).toMatchObject({ body: "Message A", clientMessageId: first.ids[0] });
  });

  it("Another_message_sent_meanwhile_does_not_lose_the_failed_one", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Hi")]);
    const app = renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Hi")).toBeInTheDocument();
    await appSettled();
    const first = failLater(thread);
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "Message A");
    await user.keyboard("{Enter}");
    await waitFor(() => {
      expect(first.ids).toHaveLength(1);
    });
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await user.click(await screen.findByRole("link", { name: /^Morgan Lee/ }));
    const box = await screen.findByRole("textbox", { name: "Message" });
    // B is being typed when A fails: B's text is not overwritten, and A is kept.
    await user.type(box, "Message B");
    first.answer();
    await waitFor(() => {
      expect(app.queryClient.getQueryCache().findAll({ queryKey: ["chat", "unsent"] })).toHaveLength(1);
    });
    await appSettled();
    expect(box).toHaveValue("Message B");
    expect(screen.queryByRole("button", { name: "Send again" })).not.toBeInTheDocument();

    // B is sent: A is still offered, in the emptied box, and goes out under its original id.
    await user.keyboard("{Enter}");
    expect(await screen.findByText("Message B", { ignore: "textarea, [aria-live]" })).toBeInTheDocument();
    await waitFor(() => {
      expect(box).toHaveValue("Message A");
    });
    expect(screen.getByText(notSent, { ignore: "[aria-live]" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    expect(await screen.findByText("Message A", { ignore: "textarea, [aria-live]" })).toBeInTheDocument();
    expect(rig.chat.messages(thread).map((m) => [m.body, m.clientMessageId])).toEqual([
      ["Hi", expect.any(String)],
      ["Message B", expect.any(String)],
      ["Message A", first.ids[0]],
    ]);
    await appSettled();
    expect(app.queryClient.getQueryCache().findAll({ queryKey: ["chat", "unsent"] })).toHaveLength(0);
  });

  it("A_kept_failed_send_ends_with_the_session_cache", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Hi")]);
    const app = renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Hi")).toBeInTheDocument();
    rig.chat.failNext("POST", `/api/chat/threads/${thread}/messages`, 500);
    const user = userEvent.setup();
    await user.type(await screen.findByRole("textbox", { name: "Message" }), "About the trade-in");
    await user.keyboard("{Enter}");
    expect(await screen.findByRole("button", { name: "Send again" })).toBeInTheDocument();
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await screen.findByRole("list", { name: "Your colleagues" });
    expect(app.queryClient.getQueryCache().findAll({ queryKey: ["chat", "unsent"] })).toHaveLength(1);
    act(() => {
      app.queryClient.clear();
    });
    expect(app.queryClient.getQueryCache().findAll({ queryKey: ["chat", "unsent"] })).toHaveLength(0);
    await user.click(await screen.findByRole("link", { name: /^Morgan Lee/ }));
    expect(await screen.findByRole("textbox", { name: "Message" })).toHaveValue("");
    expect(screen.queryByRole("button", { name: "Send again" })).not.toBeInTheDocument();
  });

  it("An_unknown_colleague_found_after_the_re_read_keeps_focus_on_the_heading", async () => {
    const rig = dealerChat();
    const nav = navigator();
    renderDealerChat("/chat", rig, { extra: nav.element });
    await screen.findByRole("list", { name: "Your colleagues" });
    await appSettled();
    const reread = rig.chat.hold("GET", "/api/chat/colleagues");
    act(() => {
      nav.go(paths.chat.colleague(fakeUserId(99)));
    });
    await reread.arrived;
    const heading = await screen.findByRole("heading", { level: 1, name: "Conversation" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    reread.release();
    const notFound = await screen.findByRole("heading", { level: 1, name: "This colleague was not found" });
    expect(notFound).toHaveFocus();
  });

  it("A_conversation_answered_not_found_keeps_focus_on_the_heading", async () => {
    const rig = dealerChat();
    rig.chat.failNext("PUT", `/api/chat/direct/${morgan}`, 404);
    renderDealerChat("/chat", rig);
    await userEvent.setup().click(await screen.findByRole("link", { name: /^Morgan Lee/ }));
    const notFound = await screen.findByRole("heading", { level: 1, name: "This colleague was not found" });
    await waitFor(() => {
      expect(notFound).toHaveFocus();
    });
    expect(document.body).not.toHaveFocus();
  });

  it("Moving_straight_between_two_conversations_focuses_the_new_heading", async () => {
    const rig = dealerChat();
    let go: (to: string) => void = () => undefined;
    function Navigator() {
      const navigate = useNavigate();
      go = (to) => void navigate(to);
      return null;
    }
    renderDealerChat(paths.chat.colleague(morgan), rig, { extra: <Navigator /> });
    const box = await screen.findByRole("textbox", { name: "Message" });
    box.focus();
    // As Back or Forward would: the address changes with focus in the box, which goes with the old conversation.
    act(() => {
      go(paths.chat.colleague(drew));
    });
    const heading = await screen.findByRole("heading", { level: 1, name: "Drew Santos" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(await screen.findByRole("textbox", { name: "Message" })).toHaveValue("");
  });
});

describe("the dealership's chat area: counts and arrivals", () => {
  it("A_message_nudge_raises_the_count_and_announces_it", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(drew);
    renderDealerChat(paths.chat.support, rig);
    const box = await screen.findByRole("textbox", { name: "Message" });
    box.focus();
    await appSettled();
    expect(within(menu()).getByRole("link", { name: "Colleagues" })).toBeInTheDocument();

    const { nudge } = rig.chat.postAs({ user: drew }, thread, "Secret words about a customer");
    rig.chat.deliver(nudge);
    expect(await within(menu()).findByRole("link", { name: "Colleagues 1 unread" })).toBeInTheDocument();
    await waitFor(() => {
      expect(shellArrivals()).toHaveTextContent("New message from Drew Santos");
    });
    expect(shellArrivals()).not.toHaveTextContent("Secret words");
    expect(box).toHaveFocus();
    expect(await axe(document.body)).toHaveNoViolations();

    // A support message while on the colleague list: its count, and the support line.
    const support = rig.chat.seedSupport(fakeMe.tenantId);
    await userEvent.setup().click(within(menu()).getByRole("link", { name: /^Colleagues/ }));
    await screen.findByRole("list", { name: "Your colleagues" });
    await appSettled();
    const posted = rig.chat.postAs({ staff: "11111111-1111-4111-8111-111111111111" }, support, "We replied");
    rig.chat.deliver(posted.nudge);
    expect(await within(menu()).findByRole("link", { name: /^DealerDynamo support 1 unread$/ })).toBeInTheDocument();
    await waitFor(() => {
      expect(shellArrivals()).toHaveTextContent("New message in DealerDynamo support");
    });
    expect(shellArrivals()).not.toHaveTextContent("We replied");
  });

  it("The_unread_counts_are_read_again_every_minute_while_the_page_is_visible", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(drew);
    renderDealerChat("/chat", rig);
    await screen.findByRole("list", { name: "Your colleagues" });
    await appSettled();
    const summaries = () => rig.chat.requests.filter((r) => r.method === "GET" && r.path === "/api/chat/summary").length;
    // A message whose nudge was lost.
    rig.chat.postAs({ user: drew }, thread, "Lost on the way");
    const before = summaries();

    // A hidden tab reads nothing on the timer.
    const visibility = vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
    rig.clock.advance(60_000);
    await appSettled();
    expect(summaries()).toBe(before);

    // Visible: the next minute reads the summary again, and the count catches up.
    visibility.mockReturnValue("visible");
    rig.clock.advance(60_000);
    expect(await within(menu()).findByRole("link", { name: "Colleagues 1 unread" })).toBeInTheDocument();
    expect(summaries()).toBe(before + 1);
    visibility.mockRestore();
  });

  it("The_support_entry_waits_for_the_summary", async () => {
    const rig = dealerChat();
    const held = rig.chat.hold("GET", "/api/chat/summary");
    renderDealerChat("/chat", rig);
    await held.arrived;
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    // Not known yet whether the user may use support: no entry until the summary says so.
    expect(menuLinks()).toEqual(["Colleagues"]);
    held.release();
    await waitFor(() => {
      expect(menuLinks()).toEqual(["Colleagues", "DealerDynamo support"]);
    });
  });

  it("The_administration_menu_counts_support_as_well", async () => {
    const rig = dealerChat({ admin: true });
    rig.chat.seedDirect(morgan, [from(morgan, "Hello")]);
    rig.chat.seedSupport(fakeMe.tenantId, [{ from: { staff: staffSubject }, body: "One" }, { from: { staff: staffSubject }, body: "Two" }]);
    server.use(...fakeAdminServer({ tenantId: fakeMe.tenantId, caller: "dealerAdmin", name: "Example Motors" }).handlers);
    renderDealerChat(paths.admin.overview, rig);
    expect(await within(await screen.findByRole("navigation", { name: "Main menu" })).findByRole("link", { name: "Chat 3 unread" })).toBeInTheDocument();
  });

  it("A_burst_of_nudges_costs_at_most_one_more_read", async () => {
    const rig = dealerChat();
    const app = renderDealerChat("/chat", rig);
    expect(await screen.findByRole("list", { name: "Your colleagues" })).toBeInTheDocument();
    await appSettled();
    const before = colleagueReads(rig.chat.requests);
    // Every read the app starts (a read started and then cancelled costs the server all the same), seen in the query cache.
    let started = 0;
    const stop = app.queryClient.getQueryCache().subscribe((event) => {
      if (event.type === "updated" && event.action.type === "fetch" && JSON.stringify(event.query.queryKey) === '["chat","colleagues"]') started += 1;
    });
    const held = rig.chat.hold("GET", "/api/chat/colleagues");
    act(() => {
      fakeRealtime().emit("presence", { userId: riley });
    });
    await held.arrived;
    // While that read is under way: five more nudges, and the last change happens.
    rig.chat.setPresence(riley, "Offline");
    for (let i = 0; i < 5; i += 1) {
      act(() => {
        fakeRealtime().emit(i % 2 === 0 ? "presence" : "message", i % 2 === 0 ? { userId: riley } : { threadId: fakeUserId(50), seq: i });
      });
    }
    expect(started).toBe(1);
    held.release();
    await appSettled();
    stop();
    expect(started).toBe(2);
    expect(colleagueReads(rig.chat.requests)).toBe(before + 2);
    // The last read saw the last change.
    expect(colleagueRows().find((row) => row.startsWith("Riley Patel"))).toContain("Offline");
  });

  it("A_message_in_a_conversation_being_opened_is_neither_counted_nor_announced_by_the_shell", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [{ from: { user: me }, body: "Earlier" }]);
    renderDealerChat("/chat", rig);
    await screen.findByRole("list", { name: "Your colleagues" });
    await appSettled();
    const opening = rig.chat.hold("PUT", `/api/chat/direct/${morgan}`);
    await userEvent.setup().click(screen.getByRole("link", { name: /^Morgan Lee/ }));
    await opening.arrived;
    const before = colleagueReads(rig.chat.requests);
    rig.chat.deliver(rig.chat.postAs({ user: morgan }, thread, "Quick question").nudge);
    await waitFor(() => {
      expect(colleagueReads(rig.chat.requests)).toBeGreaterThan(before);
    });
    await vi.waitFor(() => {
      expect(screen.queryByRole("status", { name: "Loading your colleagues" })).not.toBeInTheDocument();
    });
    expect(within(menu()).getByRole("link", { name: "Colleagues" })).toBeInTheDocument();
    expect(shellArrivals()).toBeEmptyDOMElement();
    opening.release();
    expect(await screen.findByText("Quick question")).toBeInTheDocument();
    expect(shellArrivals()).toBeEmptyDOMElement();
    await appSettled();
    // Announced once at most: the view's first read already holds it, so the view says nothing either.
    expect(screen.getByTestId("chat-arrivals").textContent.split("New message").length - 1).toBeLessThanOrEqual(1);
  });

  it("Reopening_a_colleague_s_conversation_does_not_announce_again_what_the_shell_announced", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Hi")]);
    renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Hi")).toBeInTheDocument();
    await appSettled();
    const user = userEvent.setup();
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await screen.findByRole("list", { name: "Your colleagues" });
    await appSettled();
    rig.chat.deliver(rig.chat.postAs({ user: morgan }, thread, "While you were away").nudge);
    await waitFor(() => {
      expect(shellArrivals()).toHaveTextContent("New message from Morgan Lee");
    });

    // Back to the conversation: the cache still holds the old page, the first read brings the new message; it is not said again.
    await user.click(screen.getByRole("link", { name: /^Morgan Lee/ }));
    expect(await screen.findByText("While you were away")).toBeInTheDocument();
    await appSettled();
    expect(screen.getByTestId("chat-arrivals")).toBeEmptyDOMElement();

    // A message after that first read is announced by the view, once.
    rig.chat.deliver(rig.chat.postAs({ user: morgan }, thread, "One more").nudge);
    await waitFor(() => {
      expect(screen.getByTestId("chat-arrivals")).toHaveTextContent("New message from Morgan Lee");
    });
    expect(screen.getByTestId("chat-arrivals").querySelectorAll("p")).toHaveLength(1);
  });

  it("Reopening_support_does_not_announce_again_what_the_shell_announced", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedSupport(fakeMe.tenantId, [{ from: { staff: staffSubject }, body: "How can we help?" }]);
    renderDealerChat(paths.chat.support, rig);
    expect(await screen.findByText("How can we help?")).toBeInTheDocument();
    await appSettled();
    const user = userEvent.setup();
    await user.click(within(menu()).getByRole("link", { name: "Colleagues" }));
    await screen.findByRole("list", { name: "Your colleagues" });
    await appSettled();
    rig.chat.deliver(rig.chat.postAs({ staff: staffSubject }, thread, "We fixed it").nudge);
    await waitFor(() => {
      expect(shellArrivals()).toHaveTextContent("New message in DealerDynamo support");
    });

    await user.click(within(menu()).getByRole("link", { name: /^DealerDynamo support/ }));
    expect(await screen.findByText("We fixed it")).toBeInTheDocument();
    await appSettled();
    expect(screen.getByTestId("chat-arrivals")).toBeEmptyDOMElement();
  });

  it("A_message_while_support_is_being_read_is_neither_counted_nor_announced_by_the_shell", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedSupport(fakeMe.tenantId);
    const reading = rig.chat.hold("GET", "/api/chat/support");
    renderDealerChat(paths.chat.support, rig);
    await reading.arrived;
    await vi.waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    const posted = rig.chat.postAs({ staff: staffSubject }, thread, "Hello from us");
    rig.chat.deliver(posted.nudge);
    await vi.waitFor(() => {
      expect(rig.chat.requests.filter((r) => r.path === "/api/chat/summary").length).toBeGreaterThan(1);
    });
    expect(within(menu()).getByRole("link", { name: "DealerDynamo support" })).toBeInTheDocument();
    expect(shellArrivals()).toBeEmptyDOMElement();
    reading.release();
    expect(await screen.findByText("Hello from us")).toBeInTheDocument();
  });

  it("The_open_conversation_is_not_counted_as_unread", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Hi")]);
    renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Hi")).toBeInTheDocument();
    await appSettled();
    expect(within(menu()).getByRole("link", { name: "Colleagues" })).toBeInTheDocument();

    // A message arrives in the conversation on screen; its read marker is held, so the server still counts it as unread meanwhile.
    const marker = rig.chat.hold("PUT", `/api/chat/threads/${thread}/read`);
    const before = colleagueReads(rig.chat.requests);
    const { nudge } = rig.chat.postAs({ user: morgan }, thread, "Are you there?");
    rig.chat.deliver(nudge);
    expect(await screen.findByText("Are you there?")).toBeInTheDocument();
    await marker.arrived;
    await waitFor(() => {
      expect(colleagueReads(rig.chat.requests)).toBeGreaterThan(before);
    });
    await vi.waitFor(() => {
      expect(rig.chat.requests.filter((r) => r.path === "/api/chat/colleagues" && r.method === "GET").length).toBeGreaterThan(before);
    });
    // Neither a count nor the shell's announcement for it: the conversation announces its own.
    expect(within(menu()).getByRole("link", { name: "Colleagues" })).toBeInTheDocument();
    expect(shellArrivals()).toBeEmptyDOMElement();
    marker.release();
    await appSettled();
    expect(within(menu()).getByRole("link", { name: "Colleagues" })).toBeInTheDocument();
  });

  it("The_reconnecting_line_is_shown_only_while_reconnecting_and_said_once", async () => {
    const rig = dealerChat();
    renderDealerChat("/chat", rig);
    await screen.findByRole("list", { name: "Your colleagues" });
    await vi.waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    act(() => {
      fakeRealtime().steady();
    });
    const frame = () => screen.getByRole("main").parentElement;
    const announcer = screen.getByTestId("reconnecting-announcer");
    const spoken = () =>
      [...document.querySelectorAll('[aria-live="polite"], [aria-live="assertive"], [role="status"], [role="alert"]')].filter((node) =>
        node.textContent.includes(reconnectLine),
      ).length;
    // Connected: no region, the plain layout, the hidden node empty (but there).
    expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();
    expect(frame()).toHaveClass(shellStyles.layout ?? "");
    expect(frame()).not.toHaveClass(shellStyles.layoutWithBanner ?? "");
    expect(announcer).toBeEmptyDOMElement();
    expect(announcer).not.toHaveAttribute("role");
    expect(await axe(document.body)).toHaveNoViolations();

    act(() => {
      fakeRealtime().drop();
    });
    const region = await screen.findByRole("region", { name: "Connection" });
    expect(region).toHaveTextContent(reconnectLine);
    expect(frame()).toHaveClass(shellStyles.layoutWithBanner ?? "");
    // The same hidden node says it, once; the visible line is not a live region.
    expect(screen.getByTestId("reconnecting-announcer")).toBe(announcer);
    expect(announcer).toHaveTextContent(reconnectLine);
    expect(spoken()).toBe(1);
    expect(await axe(document.body)).toHaveNoViolations();

    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    await waitFor(() => {
      expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();
    });
    expect(announcer).toBeEmptyDOMElement();
    expect(frame()).not.toHaveClass(shellStyles.layoutWithBanner ?? "");
  });

  it("A_missed_nudge_is_caught_up_on_reconnect", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedDirect(morgan, [from(morgan, "Before")]);
    const other = rig.chat.seedDirect(drew);
    renderDealerChat(paths.chat.colleague(morgan), rig);
    expect(await screen.findByText("Before")).toBeInTheDocument();
    await vi.waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    act(() => {
      fakeRealtime().steady();
    });
    await appSettled();

    act(() => {
      fakeRealtime().drop();
    });
    const region = await screen.findByRole("region", { name: "Connection" });
    expect(region).toHaveTextContent(reconnectLine);
    expect(await axe(document.body)).toHaveNoViolations();
    // Written while the connection is down: no nudge reaches the page.
    rig.chat.postAs({ user: morgan }, thread, "While you were away");
    rig.chat.postAs({ user: drew }, other, "Ping");
    await appSettled();
    expect(screen.queryByText("While you were away")).not.toBeInTheDocument();

    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    expect(await screen.findByText("While you were away")).toBeInTheDocument();
    expect(await within(menu()).findByRole("link", { name: "Colleagues 1 unread" })).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("region", { name: "Connection" })).not.toBeInTheDocument();
    });
    expect(screen.getByTestId("reconnecting-announcer")).toBeEmptyDOMElement();
  });
});

describe("the dealership's chat area: support", () => {
  it("Support_is_hidden_without_the_permission", async () => {
    const rig = dealerChat({ supportPermission: false });
    const app = renderDealerChat("/chat", rig);
    expect(await screen.findByRole("heading", { level: 1, name: "Colleagues" })).toBeInTheDocument();
    await appSettled();
    expect(menuLinks()).toEqual(["Colleagues"]);
    app.unmount();

    renderDealerChat(paths.chat.support, rig);
    expect(await screen.findByRole("heading", { level: 2, name: "DealerDynamo support is not available to you" })).toBeInTheDocument();
    expect(screen.getByText("Your account does not include DealerDynamo support.")).toBeInTheDocument();
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await appSettled();
    expect(rig.chat.requests.filter((r) => r.path === "/api/chat/support")).toEqual([]);
    expect(menuLinks()).toEqual(["Colleagues"]);
  });

  it("Leaving_while_the_read_marker_is_on_its_way_still_clears_the_count", async () => {
    const rig = dealerChat({ admin: true });
    const thread = rig.chat.seedSupport(fakeMe.tenantId, [{ from: { staff: staffSubject }, body: "One" }, { from: { staff: staffSubject }, body: "Two" }]);
    server.use(...fakeAdminServer({ tenantId: fakeMe.tenantId, caller: "dealerAdmin", name: "Example Motors" }).handlers);
    // The read marker's request is held: the person leaves the conversation before it is answered (found in a real browser).
    const marking = rig.chat.hold("PUT", `/api/chat/threads/${thread}/read`);
    renderDealerChat(paths.chat.support, rig);
    expect(await screen.findByText("Two")).toBeInTheDocument();
    await marking.arrived;
    const user = userEvent.setup();
    await user.click(within(menu()).getByRole("link", { name: "Administration" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    expect(within(menu()).getByRole("link", { name: "Chat 2 unread" })).toBeInTheDocument();
    marking.release();
    // Marked read on the server: the menu's count is read again and clears, although the conversation has gone.
    expect(await within(menu()).findByRole("link", { name: "Chat" })).toBeInTheDocument();
    expect(rig.chat.lastRead(thread)).toBe(2);
  });

  it("Support_shows_the_conversation_with_DealerDynamo", async () => {
    const rig = dealerChat();
    const thread = rig.chat.seedSupport(fakeMe.tenantId, [{ from: { staff: "11111111-1111-4111-8111-111111111111" }, body: "How can we help?" }]);
    const held = rig.chat.hold("GET", "/api/chat/support");
    renderDealerChat(paths.chat.support, rig);
    await held.arrived;
    expect(await screen.findByRole("status", { name: "Loading the conversation" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    held.release();
    expect(await screen.findByText("How can we help?")).toBeInTheDocument();
    expect(within(screen.getByRole("log", { name: "Messages" })).getByText("DealerDynamo support")).toBeInTheDocument();
    expect(
      screen.getByText("Write to DealerDynamo here. Everyone at your dealership who can use support sees this conversation."),
    ).toBeInTheDocument();
    expect(within(menu()).getByRole("link", { name: "DealerDynamo support" })).toHaveAttribute("aria-current", "page");
    expect(await axe(document.body)).toHaveNoViolations();
    expect(thread).toBeTruthy();
  });

  it("Support_refused_meanwhile_says_it_is_not_available", async () => {
    const rig = dealerChat();
    server.use(http.get("/api/chat/support", () => problemResponse(403, "forbidden", "You do not have access to this.")));
    renderDealerChat(paths.chat.support, rig);
    expect(await screen.findByRole("heading", { level: 2, name: "DealerDynamo support is not available to you" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});

describe("the dealership's chat area: when the account changes", () => {
  const bee = fakeUserId(60);
  const secret = "Our texts stopped on Tuesday";

  /** Account A on its support conversation, with a colleague in the list; then refused (the dealer suspended meanwhile). */
  async function aRefused() {
    const rig = dealerChat();
    rig.chat.seedSupport(fakeMe.tenantId, [from(me, secret)]);
    const app = renderDealerChat(paths.chat.support, rig);
    expect(await screen.findByText(secret)).toBeInTheDocument();
    await appSettled();
    expect(within(menu()).getByRole("link", { name: "Colleagues" })).toBeInTheDocument();
    const cached = () => JSON.stringify(app.queryClient.getQueryCache().getAll().map((query) => query.state.data));
    expect(cached()).toContain("Morgan Lee");
    expect(cached()).toContain(secret);
    rig.account.state.refused = true;
    server.use(http.all("/api/chat/*", () => problemResponse(403, "tenant-access-denied", "Access denied.")));
    return { rig, app, cached };
  }

  /** Account B's server: a different dealership user whose chat reads stay unanswered. */
  function bSignsIn() {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full", accountId: bee }).handlers);
    const chat = fakeChatServer({
      caller: { kind: "dealer", userId: bee, supportPermission: false },
      tenantId: fakeMe.tenantId,
      users: [{ userId: bee, displayName: "Bee Example" }],
    });
    server.use(...chat.handlers);
    const held = [chat.hold("GET", "/api/chat/summary"), chat.hold("GET", "/api/chat/colleagues"), chat.hold("GET", "/api/chat/support")];
    return { chat, held };
  }

  function expectNothingOfA(cached: () => string) {
    expect(screen.queryByText(secret)).not.toBeInTheDocument();
    expect(screen.queryByText("Morgan Lee")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /DealerDynamo support/ })).not.toBeInTheDocument();
    expect(cached()).not.toContain(secret);
    expect(cached()).not.toContain("Morgan Lee");
  }

  it("Another_tab_signing_in_as_someone_else_shows_none_of_the_previous_account_s_chat", async () => {
    const { cached } = await aRefused();
    act(() => {
      fakeRealtime().emit("presence", { userId: morgan });
    });
    expect(await screen.findByRole("heading", { level: 1, name: "You cannot use this page" })).toBeInTheDocument();

    const b = bSignsIn();
    new BroadcastChannel(sessionChannelName).postMessage("started");
    await b.held[0]?.arrived;
    expectNothingOfA(cached);
    b.held.forEach((hold) => {
      hold.release();
    });
    await appSettled();
    expectNothingOfA(cached);
  });

  it("A_check_that_could_not_reach_the_server_and_then_finds_someone_else_shows_none_of_the_previous_account_s_chat", async () => {
    const { cached } = await aRefused();
    server.use(http.get("/ops/me", () => problemResponse(503, "unavailable", "Unavailable.")));
    act(() => {
      fakeRealtime().emit("presence", { userId: morgan });
    });
    expect(await screen.findByRole("heading", { level: 1, name: "DealerDynamo cannot be reached right now" })).toBeInTheDocument();

    const b = bSignsIn();
    await userEvent.setup().click(screen.getByRole("button", { name: "Try again" }));
    await b.held[0]?.arrived;
    expectNothingOfA(cached);
  });

  it("A_check_that_finds_the_same_account_keeps_its_chat", async () => {
    const rig = dealerChat();
    rig.chat.seedSupport(fakeMe.tenantId, [from(me, secret)]);
    const app = renderDealerChat(paths.chat.support, rig);
    expect(await screen.findByText(secret)).toBeInTheDocument();
    await appSettled();
    const queries = app.queryClient.getQueryCache().getAll().length;
    // One chat read is refused, but the account is still allowed in: nothing is cleared.
    server.use(http.get("/api/chat/colleagues", () => problemResponse(403, "tenant-access-denied", "Access denied."), { once: true }));
    act(() => {
      fakeRealtime().emit("presence", { userId: morgan });
    });
    await waitFor(() => {
      expect(rig.account.requests.filter((r) => r.path === "/api/me").length).toBeGreaterThan(1);
    });
    await appSettled();
    expect(screen.getByText(secret)).toBeInTheDocument();
    expect(app.queryClient.getQueryCache().getAll().length).toBeGreaterThanOrEqual(queries);
    expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((query) => query.state.data))).toContain(secret);
  });
});
