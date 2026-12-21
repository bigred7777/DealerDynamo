import { randomUUID } from "node:crypto";
import { expect, test, type BrowserContext, type Page } from "@playwright/test";
import { expectNoAxeViolations } from "./support/axe";
import {
  adminChatLink,
  dealerChatLink,
  escapeRegExp,
  expectAccessibleAtBothWidths,
  expectSameWindow,
  gotoWithHub,
  logTraffic,
  markWindow,
  messageLog,
  messageWith,
  routeHub,
  runId,
  seedMessages,
  supportThreadId,
  tabTo,
  watchChatPush,
  watchSockets,
  withHiddenPart,
  type HubSwitch,
} from "./support/chat";
import { acceptInvitation, signInAsDealerAdmin, signedOutContext, type DealerAdmin } from "./support/dealerAdmin";
import { changeTestDealerStatus, createTestDealer, type TestDealer } from "./support/dealers";
import { operatorEmail, operatorStorageState } from "./support/operator";
import { startViewAs, stopViewAs } from "./support/viewAs";

// Chat plan Task 10: the support conversation between a dealership and DealerDynamo staff, live in two browsers on the local stack.
// One test dealer for the file: its first administrator is signed in once in a context of their own, beside a staff context (the
// operator's stored sign-in); both stay open for the whole file, so both live connections stay up from test to test. The tests run in
// order and build on each other (the conversation grows). The file ends by suspending, reactivating and closing the test dealer, so it is
// never left waiting in the development database's inbox.
// Colleague chat (two users of one dealership) is driven in people.spec.ts, where the administrator invites a colleague first.
//
// STAFF SEND BUDGET: the server takes at most 30 new messages a minute from one staff account, and every test here sends as the same
// development operator. This file sends 28 (scenario 2: 1, scenario 1: 1, scenario 5's seed: 24, the dropped connection: 1, forced
// colours: 1), and the tests can run inside one minute. Adding a staff send here (or a seed of more than 24) can make a later one answer
// 429: count before adding one, and keep this line current. (The production project, `npm run e2e:build`, sends 1 more in its own run.)

// A sign-in may wait up to 30 seconds for a fresh authenticator code, and a reconnect follows a back-off of up to 10 seconds a step.
test.describe.configure({ mode: "serial", timeout: 180_000 });
// No trace: a failure would keep the invitation token, the administrator's throwaway password and antiforgery tokens in test-results/.
test.use({ trace: "off" });

/** How long a live change may take to show: a push and one read. Nothing on these pages re-reads by itself sooner than this. */
const live = { timeout: 15_000 };
/** A reconnect: the back-off retries after 0, 2, 5 and 10 seconds. */
const reconnect = { timeout: 45_000 };

const run = runId();
const fromDealer = `E2E test message from the dealership, not a real conversation (${run})`;
const fromStaff = `E2E test reply from DealerDynamo, not a real conversation (${run})`;
const firstFromStaff = `E2E test opening message from DealerDynamo, not a real conversation (${run})`;
const keyboardLines = [`E2E test keyboard line one (${run})`, `E2E test keyboard line two (${run})`];
const whileDroppedToDealer = `E2E test reply sent while the dealership was offline, not a real conversation (${run})`;
const whileDroppedToStaff = `E2E test message sent while staff were offline, not a real conversation (${run})`;

const reconnectingLine = "Reconnecting. New messages may be delayed.";
const inboxCaption = "Dealerships with a support conversation, waiting first";

let dealer: TestDealer;
let admin: DealerAdmin;
let staffContext: BrowserContext | undefined;
let adminContext: BrowserContext | undefined;
let staff: Page;
let dealerPage: Page;
let staffHub: HubSwitch;
let dealerHub: HubSwitch;
/** The test dealer while it is still open (cleared once the last test has closed it). */
let toRetire: TestDealer | undefined;

test.beforeAll(async ({ browser }) => {
  staffContext = await browser.newContext({ storageState: operatorStorageState });
  staffHub = await routeHub(staffContext, "/hubs/staff");
  staff = await staffContext.newPage();
  watchSockets(staff);
  dealer = await createTestDealer(staff, "chat");
  toRetire = dealer;

  adminContext = await signedOutContext(browser);
  dealerHub = await routeHub(adminContext, "/hubs/notifications");
  dealerPage = await adminContext.newPage();
  watchSockets(dealerPage);
  admin = await acceptInvitation(dealerPage, dealer);
  await signInAsDealerAdmin(dealerPage, admin);
});

test.afterAll(async () => {
  await adminContext?.close();
  // A run that failed before the last test leaves its dealer open (and maybe waiting in the development inbox): close it, best effort,
  // with the staff page still signed in (never a new sign-in).
  if (toRetire !== undefined && staffContext !== undefined && !staff.isClosed()) {
    await changeTestDealerStatus(staff, toRetire, "Close").catch(() => undefined);
  }
  await staffContext?.close();
});

/** The staff inbox's row for the test dealer. */
function inboxRow(page: Page) {
  return page
    .getByRole("table", { name: inboxCaption })
    .getByRole("row")
    .filter({ has: page.getByRole("link", { name: dealer.name, exact: true }) });
}

/** The dealer's page's "Open chat" link (heard as "Open chat, {dealer}"). */
function openChatLink(page: Page) {
  return page.getByRole("link", { name: new RegExp(`^Open chat\\s*, ${escapeRegExp(dealer.name)}$`) });
}

/** The log is scrolled to its newest message. */
async function expectLogAtBottom(page: Page, what: string): Promise<void> {
  await expect
    .poll(
      () =>
        messageLog(page).evaluate((element: unknown) => {
          // Runs in the page (this project's types have no DOM).
          const log = element as { scrollTop: number; clientHeight: number; scrollHeight: number };
          return log.scrollTop + log.clientHeight >= log.scrollHeight - 2;
        }),
      { message: `${what}: the log is at the bottom` },
    )
    .toBe(true);
}

// Scenario 3: the administrator's Colleagues page says nobody else at the dealership can chat yet. The support page is empty.
test("the administrator's Colleagues page says nobody else can chat yet", async () => {
  await expect(dealerPage).toHaveURL(/\/admin$/);
  // No count yet: the summary was read and says nothing is unread.
  await expect(adminChatLink(dealerPage)).toHaveAccessibleName("Chat");
  await expectAccessibleAtBothWidths(dealerPage, "the administration overview with the Chat entry");

  await adminChatLink(dealerPage).click();
  await expect(dealerPage).toHaveURL(/\/chat$/);
  const heading = dealerPage.getByRole("heading", { level: 1, name: "Colleagues" });
  await expect(heading).toBeFocused();
  await expect(dealerPage.getByText("Nobody else at your dealership can chat yet")).toBeVisible();
  await expect(dealerPage.getByText("Colleagues appear here once they have accounts.")).toBeVisible();
  const menu = dealerPage.getByRole("navigation", { name: "Main menu" });
  // An administrator holds lead.read, so chat's menu also leads to the CRM area (CRM daily work).
  await expect(menu.getByRole("link")).toHaveText(["Colleagues", "DealerDynamo support", "CRM", "Administration"]);
  await expect(dealerPage.getByText(`${dealer.name} Chat`, { exact: true })).toBeVisible();
  await expectAccessibleAtBothWidths(dealerPage, "Colleagues, nobody else yet");

  await menu.getByRole("link", { name: "DealerDynamo support" }).click();
  await expect(dealerPage.getByRole("heading", { level: 1, name: "DealerDynamo support" })).toBeFocused();
  await expect(dealerPage.getByText("Write to DealerDynamo here. Everyone at your dealership who can use support sees this conversation.")).toBeVisible();
  await expect(messageLog(dealerPage).getByText("No messages yet.")).toBeVisible();
  await expect(dealerPage.getByRole("textbox", { name: "Message" })).toBeVisible();
  await expectAccessibleAtBothWidths(dealerPage, "DealerDynamo support, no messages yet");

  await menu.getByRole("link", { name: "Administration" }).click();
  await expect(dealerPage.getByRole("heading", { level: 1, name: "Overview" })).toBeVisible();
});

// Scenario 2: staff start the conversation from the dealer's page; the administrator's menu count rises without a reload, and clears once
// the reply has been on screen.
test("staff start a conversation from the dealer's page and the administrator's count rises without a reload", async () => {
  await expect(adminChatLink(dealerPage)).toHaveAccessibleName("Chat");
  const mark = await markWindow(dealerPage);

  await staff.goto(dealer.path);
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "the dealer's page with Open chat");
  await openChatLink(staff).click();
  await expect(staff).toHaveURL(new RegExp(`/chats/${dealer.id}$`));
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  await expect(messageLog(staff).getByText("No messages yet. Your reply starts the conversation with this dealer.")).toBeVisible();
  await expect(staff.getByText("The dealership sees every staff reply as from DealerDynamo support.")).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "a dealer's conversation, never written");

  const pushed = watchChatPush(dealerPage, "/hubs/notifications", "message");
  await staff.getByRole("textbox", { name: "Message" }).fill(firstFromStaff);
  await staff.getByRole("button", { name: "Send" }).click();
  await expect(messageWith(staff, firstFromStaff)).toContainText("You");

  await pushed.received();
  await expect(adminChatLink(dealerPage)).toHaveAccessibleName(withHiddenPart("Chat", "1 unread"), live);
  await expectSameWindow(dealerPage, mark, "the administrator's count");
  await expectAccessibleAtBothWidths(dealerPage, "the administration overview with 1 unread");

  // The administrator reads it: staff appear as DealerDynamo support, never by address.
  const marked = dealerPage.waitForResponse(
    (r) => r.request().method() === "PUT" && /^\/api\/chat\/threads\/[^/]+\/read$/.test(new URL(r.url()).pathname),
    live,
  );
  await adminChatLink(dealerPage).click();
  await dealerPage.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: /^DealerDynamo support/ }).click();
  await expect(messageWith(dealerPage, firstFromStaff)).toContainText("DealerDynamo support");
  await expect(dealerPage.getByText(operatorEmail())).toHaveCount(0);
  // Marked read because it was on screen (the real IntersectionObserver), and the person moves on at once: back on the overview the
  // count has gone (the marker's answer re-reads the counts even after the conversation was left).
  expect((await marked).status()).toBe(204);
  await dealerPage.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: "Administration" }).click();
  await expect(dealerPage.getByRole("heading", { level: 1, name: "Overview" })).toBeVisible();
  await expect(adminChatLink(dealerPage)).toHaveAccessibleName("Chat", live);
});

// Scenario 1: the administrator writes; staff see the dealer waiting without a reload; staff reply; the administrator sees "DealerDynamo
// support" and the reply without a reload; the inbox says Answered.
test("the administrator writes, staff see the dealer waiting, reply, and the inbox says Answered", async () => {
  // Each page's connection has answered its handshake before anything is sent, so a push cannot be missed while it connects.
  await gotoWithHub(staff, "/chats", "/hubs/staff");
  await expect(staff.getByRole("heading", { level: 1, name: "Dealer chat" })).toBeVisible();
  await expect(inboxRow(staff)).toContainText("Answered");
  const staffMark = await markWindow(staff);

  await gotoWithHub(dealerPage, "/chat/support", "/hubs/notifications");
  await expect(dealerPage.getByRole("heading", { level: 1, name: "DealerDynamo support" })).toBeVisible();
  await expect(messageWith(dealerPage, firstFromStaff)).toBeVisible();
  const dealerMark = await markWindow(dealerPage);

  const staffPushed = watchChatPush(staff, "/hubs/staff", "support");
  const box = dealerPage.getByRole("textbox", { name: "Message" });
  await box.fill(fromDealer);
  await box.press("Enter");
  await expect(messageWith(dealerPage, fromDealer)).toContainText("You");
  await expect(box).toHaveValue("");

  await staffPushed.received();
  await expect(inboxRow(staff)).toContainText(/Waiting since /, live);
  await expect(dealerChatLink(staff)).toHaveAccessibleName(/^Dealer chat\s*\d+ dealerships? waiting$/, live);
  await expectSameWindow(staff, staffMark, "the staff inbox");
  await expectAccessibleAtBothWidths(staff, "the staff inbox with the dealer waiting");

  await inboxRow(staff).getByRole("link", { name: dealer.name, exact: true }).click();
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  await expect(messageWith(staff, fromDealer)).toContainText(admin.name);
  await expect(staff.getByText(/^Waiting since /)).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "a dealer's conversation, waiting");

  const dealerPushed = watchChatPush(dealerPage, "/hubs/notifications", "message");
  await staff.getByRole("textbox", { name: "Message" }).fill(fromStaff);
  await staff.getByRole("textbox", { name: "Message" }).press("Enter");
  await expect(messageWith(staff, fromStaff)).toContainText("You");

  await dealerPushed.received();
  await expect(messageWith(dealerPage, fromStaff)).toContainText("DealerDynamo support", live);
  await expectSameWindow(dealerPage, dealerMark, "the administrator's conversation");
  await expect(dealerPage.getByText(operatorEmail())).toHaveCount(0);
  await expectLogAtBottom(dealerPage, "after a reply arrived at the bottom");
  await expectAccessibleAtBothWidths(dealerPage, "DealerDynamo support with messages");

  await staff.getByRole("navigation", { name: "Breadcrumb" }).getByRole("link", { name: "Dealer chat" }).click();
  await expect(staff.getByRole("heading", { level: 1, name: "Dealer chat" })).toBeVisible();
  await expect(inboxRow(staff)).toContainText("Answered");
});

// Scenario 5: keyboard only. Open support from the administration menu, write two lines (Shift+Enter), send with Enter, and reach "Show
// earlier messages" (the conversation is seeded past one page of 50 first).
test("keyboard only: open support, write, send and reach Show earlier messages", async () => {
  // 3 messages so far; 48 more makes 51, one more than the first page holds.
  const thread = await supportThreadId(dealerPage);
  await seedMessages(dealerPage, `/api/chat/threads/${thread}/messages`, 24, "the dealership");
  await seedMessages(staff, `/ops/tenants/${dealer.id}/chat/messages`, 24, "DealerDynamo");

  await dealerPage.goto("/admin");
  await expect(dealerPage.getByRole("heading", { level: 1, name: "Overview" })).toBeVisible();
  await tabTo(dealerPage, adminChatLink(dealerPage));
  await dealerPage.keyboard.press("Enter");
  await expect(dealerPage.getByRole("heading", { level: 1, name: "Colleagues" })).toBeFocused();
  await tabTo(dealerPage, dealerPage.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: /^DealerDynamo support/ }));
  await dealerPage.keyboard.press("Enter");
  await expect(dealerPage.getByRole("heading", { level: 1, name: "DealerDynamo support" })).toBeFocused();
  await expect(messageLog(dealerPage).getByRole("button", { name: "Show earlier messages" })).toBeVisible();
  await expectLogAtBottom(dealerPage, "on opening");
  await expectAccessibleAtBothWidths(dealerPage, "DealerDynamo support with earlier messages to show");

  const box = dealerPage.getByRole("textbox", { name: "Message" });
  await tabTo(dealerPage, box);
  await dealerPage.keyboard.type(keyboardLines[0] ?? "");
  await dealerPage.keyboard.press("Shift+Enter");
  await dealerPage.keyboard.type(keyboardLines[1] ?? "");
  // Shift+Enter made a new line and sent nothing.
  await expect(box).toHaveValue(keyboardLines.join("\n"));
  await expect(messageWith(dealerPage, keyboardLines[0] ?? "")).toHaveCount(0);
  await dealerPage.keyboard.press("Enter");
  const sent = messageWith(dealerPage, keyboardLines[0] ?? "");
  await expect(sent).toContainText("You");
  await expect(sent).toContainText(keyboardLines[1] ?? "");
  await expect(box).toHaveValue("");
  await expect(box).toBeFocused();
  await expectLogAtBottom(dealerPage, "after the own send");

  const earlier = messageLog(dealerPage).getByRole("button", { name: "Show earlier messages" });
  await tabTo(dealerPage, earlier, { backward: true });
  await dealerPage.keyboard.press("Enter");
  const start = messageLog(dealerPage).getByText("This is the start of the conversation.");
  await expect(start).toBeFocused();
  await expect(messageWith(dealerPage, firstFromStaff)).toBeVisible();
  await expectAccessibleAtBothWidths(dealerPage, "DealerDynamo support from the start");
});

// The live connection drops on both sides: each page says it is reconnecting, and a message sent meanwhile (its push lost) shows once
// the connection is back, without a reload.
test("a dropped connection says Reconnecting and catches up when it is back", async () => {
  // The administrator on support; staff on the dealer's conversation.
  await gotoWithHub(staff, `/chats/${dealer.id}`, "/hubs/staff");
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  const dealerMark = await markWindow(dealerPage);
  const staffMark = await markWindow(staff);

  await dealerHub.drop();
  const dealerLine = dealerPage.getByRole("region", { name: "Connection" });
  await expect(dealerLine).toContainText(reconnectingLine);
  await expectAccessibleAtBothWidths(dealerPage, "DealerDynamo support while reconnecting");
  await staff.getByRole("textbox", { name: "Message" }).fill(whileDroppedToDealer);
  await staff.getByRole("button", { name: "Send" }).click();
  await expect(messageWith(staff, whileDroppedToDealer)).toContainText("You");
  // Nothing reaches the administrator while the connection is down.
  await expect(messageWith(dealerPage, whileDroppedToDealer)).toHaveCount(0);
  dealerHub.allow();
  await expect(dealerLine).toHaveCount(0, reconnect);
  await expect(messageWith(dealerPage, whileDroppedToDealer)).toContainText("DealerDynamo support", live);
  await expectSameWindow(dealerPage, dealerMark, "the administrator's catch-up");

  await staffHub.drop();
  const staffLine = staff.getByRole("region", { name: "Connection" });
  await expect(staffLine).toContainText(reconnectingLine);
  await expectAccessibleAtBothWidths(staff, "a dealer's conversation while reconnecting");
  await dealerPage.getByRole("textbox", { name: "Message" }).fill(whileDroppedToStaff);
  await dealerPage.getByRole("textbox", { name: "Message" }).press("Enter");
  await expect(messageWith(dealerPage, whileDroppedToStaff)).toContainText("You");
  await expect(messageWith(staff, whileDroppedToStaff)).toHaveCount(0);
  staffHub.allow();
  await expect(staffLine).toHaveCount(0, reconnect);
  await expect(messageWith(staff, whileDroppedToStaff)).toContainText(admin.name, live);
  await expectSameWindow(staff, staffMark, "the staff catch-up");

  // The same line on the staff inbox.
  await gotoWithHub(staff, "/chats", "/hubs/staff");
  await expect(staff.getByRole("heading", { level: 1, name: "Dealer chat" })).toBeVisible();
  await staffHub.drop();
  await expect(staff.getByRole("region", { name: "Connection" })).toContainText(reconnectingLine);
  await expectAccessibleAtBothWidths(staff, "the staff inbox while reconnecting");
  staffHub.allow();
  await expect(staff.getByRole("region", { name: "Connection" })).toHaveCount(0, reconnect);
});

// Scenario 6 (the rest): the pages and states not reached above, axe with colour contrast at 1280 and 1024 px. Forced colours on the
// support page and the administration menu with a count.
test("every other chat page and state passes axe in a real browser at 1280 and 1024 px", async () => {
  await dealerPage.goto(`/chat/colleagues/${randomUUID()}`);
  await expect(dealerPage.getByRole("heading", { level: 1, name: "This colleague was not found" })).toBeVisible();
  await expect(dealerPage.getByRole("link", { name: "Back to your colleagues" })).toBeVisible();
  await expectAccessibleAtBothWidths(dealerPage, "a colleague that was not found");

  await dealerPage.goto("/chat/no-such-page");
  await expect(dealerPage.getByRole("heading", { level: 1, name: "Page not found" })).toBeVisible();
  await expect(dealerPage.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: "Colleagues" })).toBeVisible();
  await expectAccessibleAtBothWidths(dealerPage, "not found inside the chat area");

  await staff.goto(`/chats/${randomUUID()}`);
  await expect(staff.getByRole("heading", { level: 1, name: "Page not found" })).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "a staff conversation for an unknown dealer");
  await staff.goto("/chats/not-a-dealer-id");
  await expect(staff.getByRole("heading", { level: 1, name: "Page not found" })).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "a staff conversation address that is not a dealer id");

  // Forced colours: a new reply gives the administration menu a count.
  await gotoWithHub(dealerPage, "/admin", "/hubs/notifications");
  await expect(adminChatLink(dealerPage)).toHaveAccessibleName("Chat");
  await staff.goto(`/chats/${dealer.id}`);
  await staff.getByRole("textbox", { name: "Message" }).fill(`E2E test reply for the forced colours check (${run})`);
  await staff.getByRole("button", { name: "Send" }).click();
  await expect(adminChatLink(dealerPage)).toHaveAccessibleName(withHiddenPart("Chat", "1 unread"), live);
  await dealerPage.emulateMedia({ forcedColors: "active" });
  // The count keeps an edge of its own when forced colours drop its background.
  const count = adminChatLink(dealerPage).locator("span:has(> [aria-hidden=\"true\"])");
  await expect(count).toHaveCSS("border-top-style", "solid");
  await expectNoAxeViolations(dealerPage, "the administration menu with a count in forced colours", { forcedColors: true });
  await dealerPage.goto("/chat/support");
  await expect(messageLog(dealerPage)).toBeVisible();
  await expectNoAxeViolations(dealerPage, "DealerDynamo support in forced colours", { forcedColors: true });
  await dealerPage.emulateMedia({ forcedColors: "none" });
});

// Scenario 4: while staff view as the dealer there is no chat entry, no chat request and no dealership connection, and /chat is not
// reachable (it leads to the staff console).
test("while viewing as the dealer there is no chat entry and /chat is not reachable", async () => {
  // A positive control for the log: the administrator's own area reads chat and holds the dealership connection.
  const control = logTraffic(dealerPage);
  await dealerPage.goto("/admin");
  await expect(adminChatLink(dealerPage)).toBeVisible();
  await expect.poll(() => control.requests.some((r) => r.path.startsWith("/api/chat/")), live).toBe(true);
  await expect.poll(() => control.sockets.some((s) => s.path === "/hubs/notifications"), live).toBe(true);
  control.stop();

  const traffic = logTraffic(staff);
  await startViewAs(staff, dealer, "End-to-end test: checking that chat is not part of the view");
  const menu = staff.getByRole("navigation", { name: "Main menu" });
  await expect(menu.getByRole("link")).toHaveText([
    "Overview",
    "People",
    "Onboarding progress",
    "Messaging providers",
    "Messaging settings",
    "Contract and limits",
    "Usage",
    "History",
  ]);
  for (const page of ["Usage", "History", "Overview"]) {
    await menu.getByRole("link", { name: page }).click();
    await expect(staff.getByRole("heading", { level: 1, name: page })).toBeVisible();
    await expect(menu.getByRole("link", { name: /Chat/ })).toHaveCount(0);
  }

  // Typed by hand, /chat is the dealership's area: staff are taken to their own start page.
  for (const address of ["/chat", "/chat/support"]) {
    await staff.goto(address);
    await expect(staff).toHaveURL(/\/dealers$/);
    await expect(staff.getByRole("heading", { level: 1, name: "Dealers" })).toBeVisible();
  }

  // Back to the view (resumed from the server's list of open views), then stop it.
  await staff.goto(`/view-as/${dealer.id}`);
  await expect(staff.getByRole("region", { name: "Viewing as the dealer" })).toBeVisible();
  await expect(menu.getByRole("link", { name: /Chat/ })).toHaveCount(0);
  await stopViewAs(staff, dealer);
  traffic.stop();

  expect(traffic.requests.filter((r) => r.path.startsWith("/api/chat")), "no dealership chat request").toEqual([]);
  // The server's chat paths only (the dev server also serves the app's own source files, and the address typed above is a page load).
  const chatApi = (path: string) => /^\/(api|ops)\/(.+\/)?chat(\/|$)/.test(path);
  expect(traffic.requests.filter((r) => r.at.startsWith("/view-as") && chatApi(r.path)), "no chat read while viewing").toEqual([]);
  expect(traffic.sockets.filter((s) => s.path === "/hubs/notifications"), "no dealership connection").toEqual([]);
});

// The staff-only states of a dealer that is suspended and then closed, and the end of the file: the test dealer is closed, so it is
// listed but never counted as waiting in the development database's inbox.
test("a suspended and a closed dealer's conversation, and the test dealer retired", async () => {
  await changeTestDealerStatus(staff, dealer, "Suspend");
  await staff.goto(`/chats/${dealer.id}`);
  await expect(staff.getByText("This dealer is suspended")).toBeVisible();
  await expect(staff.getByRole("textbox", { name: "Message" })).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "a suspended dealer's conversation");

  await changeTestDealerStatus(staff, dealer, "Reactivate");
  await changeTestDealerStatus(staff, dealer, "Close");
  await staff.goto(`/chats/${dealer.id}`);
  await expect(staff.getByText("This dealer is closed. You can read the conversation but not reply.")).toBeVisible();
  await expect(staff.getByRole("textbox", { name: "Message" })).toHaveCount(0);
  await expectAccessibleAtBothWidths(staff, "a closed dealer's conversation");

  toRetire = undefined;
  await staff.goto("/chats");
  await expect(inboxRow(staff)).toContainText("Closed. No reply possible.");
  await expectAccessibleAtBothWidths(staff, "the staff inbox with a closed dealer");
});
