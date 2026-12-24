import { expect, test, type BrowserContext, type Locator, type Page, type WebSocket as PlaywrightSocket } from "@playwright/test";
import { expectNoAxeViolations } from "./support/axe";
import {
  expectAccessibleAtBothWidths,
  expectSameWindow,
  gotoWithHub,
  hubSockets,
  markWindow,
  messageWith,
  runId,
  tabTo,
  watchChatPush,
  watchSockets,
} from "./support/chat";
import {
  acceptInvitationAs,
  newPassword,
  signInAsDealerAdmin,
  signedOutContext,
  submitInvitation,
  type DealerAdmin,
} from "./support/dealerAdmin";
import { changeTestDealerStatus, createTestDealer, uniqueId, type TestDealer } from "./support/dealers";
import { invitationTokens } from "./support/mail";
import { operatorStorageState } from "./support/operator";
import { signIn } from "./support/signIn";
import { freshCode } from "./support/totp";
import { startViewAs, stopViewAs, viewAsBanner } from "./support/viewAs";

// User management plan Task 6: People on the local stack, and the first real colleague conversation. One test dealer for the file. Staff
// first send its first administrator's invitation again from the dealer's page (final review D2); the administrator accepts the second
// link. The administrator then invites a colleague as Salesperson (keyboard only); the invitation is read from the development mail folder; it
// is sent again, and the first link no longer works; the colleague accepts, lands on /chat, and the two chat both ways without a reload;
// the administrator deactivates the colleague, whose next request is refused and whose page ends on the access-denied page by itself
// within about a minute; the administrator reads the conversation read-only and History shows every step. Staff then view People as
// the dealer, read only. The tests run in order and build on each other. The test dealer is closed in afterAll.
//
// SIGN-INS: none for the operator (the setup project's stored sign-in); the administrator once; the colleague twice (the second refused
// after deactivation). Each is its own account, well inside 10 per 15 minutes. INVITATION EMAILS: 2 of the dealership's 20 an hour (the
// address-in-use attempt sends and counts nothing; the staff console's two to the first administrator are not limited). CHAT SENDS: 2 by
// each person, far inside 30 a minute.

// A sign-in may wait up to 30 seconds for a fresh authenticator code, and the deactivation test waits up to 90 seconds for the page.
test.describe.configure({ mode: "serial", timeout: 180_000 });
// No trace: a failure would keep the invitation tokens, the throwaway passwords and antiforgery tokens in test-results/.
test.use({ trace: "off" });

/** How long a live change may take to show: a push and one read. */
const live = { timeout: 15_000 };
/** From the deactivation: the person's status is re-read within a minute (their summary re-read, or heartbeat), plus some slack. */
const signedOutWithin = 90_000;

const run = runId();
const toColleague = `E2E test message to a colleague, not a real conversation (${run})`;
const fromColleague = `E2E test reply from a colleague, not a real conversation (${run})`;
const refusedSend = `E2E test message sent after being deactivated, not a real conversation (${run})`;

const colleague = { name: "Riley Example", email: `e2e-colleague-${uniqueId()}@example.com` };

let dealer: TestDealer;
let admin: DealerAdmin;
let riley: DealerAdmin;
let rileyId: string;
/** The colleague's live connection, as opened by their last full page load. */
let rileyHub: PlaywrightSocket;
let staffContext: BrowserContext | undefined;
let adminContext: BrowserContext | undefined;
let rileyContext: BrowserContext | undefined;
let staff: Page;
let adminPage: Page;
let rileyPage: Page;
/** The test dealer while it is still open. */
let toRetire: TestDealer | undefined;

test.beforeAll(async ({ browser }) => {
  staffContext = await browser.newContext({ storageState: operatorStorageState });
  staff = await staffContext.newPage();
  dealer = await createTestDealer(staff, "people");
  toRetire = dealer;

  adminContext = await signedOutContext(browser);
  adminPage = await adminContext.newPage();
  watchSockets(adminPage);
});

test.afterAll(async () => {
  await rileyContext?.close();
  await adminContext?.close();
  // Closed, best effort, with the staff page still signed in (never a new sign-in).
  if (toRetire !== undefined && staffContext !== undefined && !staff.isClosed()) {
    await changeTestDealerStatus(staff, toRetire, "Close").catch(() => undefined);
  }
  await staffContext?.close();
});

/** The People list's group section headed `heading` (for example "Active (2)"). */
function group(page: Page, heading: string): Locator {
  return page.getByRole("region", { name: heading });
}

/** The colleague list's row (a link) for `name`. */
function colleagueRow(page: Page, name: string): Locator {
  return page.getByRole("list", { name: "Your colleagues" }).getByRole("link").filter({ hasText: name });
}

/** The element that has focus holds `text`. */
async function expectFocusOn(page: Page, text: string): Promise<void> {
  await expect(page.locator(":focus")).toContainText(text);
}

/** Opens People from the administration menu (a fresh read: the dealer's list is read once per visit). */
async function openPeople(page: Page): Promise<void> {
  await page.goto("/admin/people");
  await expect(page.getByRole("heading", { level: 1, name: "People" })).toBeVisible();
  await expect(page.getByText("Loading people")).toHaveCount(0);
}

// Final review D2: before the first administrator accepts, the staff console lists them under "Administrators waiting to join" in the
// dealer page's "People and access" and sends their invitation again; the first link then no longer works, the second does, and once
// they have joined they are no longer waiting. The administrator then signs in for the rest of the file.
test("staff send the first administrator's invitation again before they accept", async () => {
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  const invitations = staff.getByRole("region", { name: "People and access" });
  await expect(invitations).toContainText(`${dealer.adminName} has not accepted the invitation yet.`);
  await expectAccessibleAtBothWidths(staff, "a dealer's page with an administrator invitation");
  await invitations.getByRole("button", { name: `Send invitation again, ${dealer.adminName}` }).click();
  await expectFocusOn(staff, `The invitation was sent to ${dealer.adminName} again. The earlier link no longer works.`);

  // Exactly two: the one sent when the dealer was created, and the one sent again.
  const sent = await invitationTokens(dealer.adminEmail, 2);
  // No assertion here may print a token or a link on failure: only counts, paths and yes/no answers.
  expect(sent.length, "invitations to the first administrator").toBe(2);
  const [first, latest] = sent;
  if (first === undefined || latest === undefined) throw new Error("Two invitations were expected.");
  expect(latest.token === first.token, "the two links differ").toBe(false);
  await submitInvitation(adminPage, first.token, newPassword());
  await expect(adminPage.getByText(/expired or was already used/)).toBeVisible();
  admin = await acceptInvitationAs(
    adminPage,
    { email: dealer.adminEmail, name: dealer.adminName, landing: (p) => p.getByRole("heading", { level: 1, name: "Overview" }) },
    latest.token,
  );
  await signInAsDealerAdmin(adminPage, admin);

  await staff.reload();
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  await expect(staff.getByRole("navigation", { name: "Dealer sections" })).toBeVisible();
  await expect(staff.getByRole("region", { name: "People and access" }).getByRole("table")).toContainText(dealer.adminName);
  await expect(staff.getByText(`${dealer.adminName} has not accepted the invitation yet.`)).toHaveCount(0);
});

// The administrator is the only person; they invite a colleague as Salesperson using only the keyboard, after the form has refused an
// empty attempt. The list then shows the colleague as Invited with the day the link ends.
test("keyboard only: the only administrator invites a colleague as Salesperson", async () => {
  await openPeople(adminPage);
  await expect(group(adminPage, "Active (1)")).toContainText(admin.name);
  await expect(adminPage.getByText("You are the only person here.")).toBeVisible();
  await expectAccessibleAtBothWidths(adminPage, "People with only the administrator");

  await tabTo(adminPage, adminPage.getByRole("link", { name: "Invite a person" }));
  await adminPage.keyboard.press("Enter");
  await expect(adminPage.getByRole("heading", { level: 1, name: "Invite a person" })).toBeVisible();
  await expect(adminPage.getByText("We email them a link to join your dealership. The link works for 7 days.")).toBeVisible();
  const nameBox = adminPage.getByRole("textbox", { name: /^Name/ });
  const emailBox = adminPage.getByRole("textbox", { name: /^Email address/ });
  const salesperson = adminPage.getByRole("checkbox", { name: /^Salesperson/ });
  const send = adminPage.getByRole("button", { name: "Send invitation" });

  // Sent empty: the client's own checks, the first field with a problem focused. Nothing reaches the server.
  await tabTo(adminPage, send);
  await adminPage.keyboard.press("Enter");
  await expect(nameBox).toBeFocused();
  await expect(adminPage.getByText("Make them an administrator or choose at least one role.")).toBeVisible();
  await expectAccessibleAtBothWidths(adminPage, "Invite a person with field problems");

  await adminPage.keyboard.type(colleague.name);
  await tabTo(adminPage, emailBox);
  await adminPage.keyboard.type(colleague.email);
  await tabTo(adminPage, salesperson);
  await adminPage.keyboard.press("Space");
  await expect(salesperson).toBeChecked();
  await tabTo(adminPage, send);
  await adminPage.keyboard.press("Enter");

  await expect(adminPage).toHaveURL(/\/admin\/people$/);
  await expectFocusOn(adminPage, `${colleague.name} is invited. We emailed them a link to join, which works for 7 days.`);
  await expect(group(adminPage, "Invited (1)").getByRole("row").filter({ hasText: colleague.email })).toContainText(
    /Invitation expires \d{1,2} [A-Z][a-z]{2} \d{4}/,
  );
  await expect(group(adminPage, "Active (1)")).toContainText(admin.name);
  await expectAccessibleAtBothWidths(adminPage, "People with an Invited colleague and the notice");
});

// The same address again, in another case and with spaces around it, is refused as in use with a link to the person: nothing is sent.
test("the same address in another case and with spaces is refused as in use, with a link to the person", async () => {
  await adminPage.goto("/admin/people/invite");
  await expect(adminPage.getByRole("heading", { level: 1, name: "Invite a person" })).toBeVisible();
  await adminPage.getByRole("textbox", { name: /^Name/ }).fill("Riley Again Example");
  await adminPage.getByRole("textbox", { name: /^Email address/ }).fill(`  ${colleague.email.toUpperCase()}  `);
  await adminPage.getByRole("checkbox", { name: /^Salesperson/ }).check();
  await adminPage.getByRole("button", { name: "Send invitation" }).click();

  await expectFocusOn(adminPage, "Someone at your dealership already has this address.");
  await expect(adminPage.getByText("Nothing was sent.")).toBeVisible();
  const link = adminPage.getByRole("link", { name: `Open ${colleague.name}'s page` });
  await expect(link).toBeVisible();
  await expectAccessibleAtBothWidths(adminPage, "Invite a person, address in use");
  await link.click();
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  rileyId = (/\/admin\/people\/([0-9a-f-]{36})$/i.exec(new URL(adminPage.url()).pathname) ?? [])[1] ?? "";
  expect(rileyId, "the person's id in the page's address").not.toBe("");
});

// The invitation is in the development mail folder. "Send again" makes a new link and the first one no longer works.
test("the invitation is in the mail folder, Send again voids the first link", async ({ browser }) => {
  await adminPage.goto(`/admin/people/${rileyId}`);
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await expect(adminPage.getByText(/^Invited\. The invitation expires \d{1,2} [A-Z][a-z]{2} \d{4}\.$/)).toBeVisible();
  for (const action of ["Send again", "Withdraw invitation", "Edit"]) {
    await expect(adminPage.getByRole("button", { name: action })).toBeVisible();
  }
  await expect(adminPage.getByRole("button", { name: "Deactivate" })).toHaveCount(0);
  await expectAccessibleAtBothWidths(adminPage, "an Invited person's page");

  await adminPage.getByRole("button", { name: "Send again" }).click();
  await expectFocusOn(adminPage, `The invitation was sent to ${colleague.name} again. The earlier link no longer works.`);

  // Exactly two: the invitation and the one sent again (the refused address-in-use attempt sent nothing).
  const invitations = await invitationTokens(colleague.email, 2);
  // No assertion here may print a token or a link on failure: only counts, paths and yes/no answers.
  expect(invitations.length, "invitations to the colleague").toBe(2);
  for (const invitation of invitations) expect(invitation.path).toBe("/account/accept-invite");
  const [first, latest] = invitations;
  if (first === undefined || latest === undefined) throw new Error("Two invitations were expected.");
  expect(latest.token === first.token, "the two links differ").toBe(false);

  rileyContext = await signedOutContext(browser);
  rileyPage = await rileyContext.newPage();
  watchSockets(rileyPage);
  await submitInvitation(rileyPage, first.token, newPassword());
  await expect(rileyPage.getByText(/expired or was already used/)).toBeVisible();

  // The latest link works: the colleague sets a password, sets up the authenticator and lands on My day.
  riley = await acceptInvitationAs(
    rileyPage,
    { ...colleague, landing: (p) => p.getByRole("heading", { level: 1, name: "My day" }) },
    latest.token,
  );
});

// The colleague, a Salesperson, is not an administrator: they land on the CRM area's My day (CRM daily work: a person with lead.read),
// whose menu has the CRM pages and Chat; Chat lists the administrator. The administrator sees them Active.
test("the colleague signs in and lands on My day; the administrator sees them Active", async () => {
  await signIn(rileyPage, riley.account);
  await expect(rileyPage).toHaveURL(/\/crm$/);
  await expect(rileyPage.getByRole("navigation", { name: "Main menu" }).getByRole("link")).toHaveText(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Chat"]);
  await expectAccessibleAtBothWidths(rileyPage, "the colleague's My day");
  await rileyPage.getByRole("navigation", { name: "Main menu" }).getByRole("link", { name: "Chat" }).click();
  await expect(rileyPage.getByRole("heading", { level: 1, name: "Colleagues" })).toBeVisible();
  await expect(colleagueRow(rileyPage, admin.name)).toBeVisible();
  await expectAccessibleAtBothWidths(rileyPage, "the colleague's Colleagues page");

  await openPeople(adminPage);
  await expect(group(adminPage, "Active (2)")).toContainText(colleague.name);
  await expect(adminPage.getByRole("heading", { name: /^Invited/ })).toHaveCount(0);
  await expectAccessibleAtBothWidths(adminPage, "People with two Active people");
  await adminPage.getByRole("link", { name: colleague.name }).click();
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await expect(adminPage.getByText("Active", { exact: true })).toBeVisible();
  await expect(adminPage.getByRole("button", { name: "Deactivate" })).toBeVisible();
  await expectAccessibleAtBothWidths(adminPage, "an Active person's page");
});

// The first colleague conversation: each side's change arrives by a push and shows without a reload.
test("the administrator and the colleague chat both ways without a reload", async () => {
  // Both connections have answered their handshakes before anything is sent.
  rileyHub = await gotoWithHub(rileyPage, "/chat", "/hubs/notifications");
  await expect(colleagueRow(rileyPage, admin.name)).toBeVisible();
  const rileyMark = await markWindow(rileyPage);

  await gotoWithHub(adminPage, "/chat", "/hubs/notifications");
  await expect(adminPage.getByRole("heading", { level: 1, name: "Colleagues" })).toBeVisible();
  await expect(colleagueRow(adminPage, colleague.name)).toContainText("Online", live);
  await colleagueRow(adminPage, colleague.name).click();
  await expect(adminPage).toHaveURL(new RegExp(`/chat/colleagues/${rileyId}$`, "i"));
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  const box = adminPage.getByRole("textbox", { name: "Message" });
  await expect(box).toBeVisible();
  const adminMark = await markWindow(adminPage);

  const toRiley = watchChatPush(rileyPage, "/hubs/notifications", "message");
  await box.fill(toColleague);
  await box.press("Enter");
  await expect(messageWith(adminPage, toColleague)).toContainText("You");
  await toRiley.received();
  await expect(colleagueRow(rileyPage, admin.name)).toHaveAccessibleName(new RegExp(`^${admin.name}.*1\\s*unread`), live);
  await expectSameWindow(rileyPage, rileyMark, "the colleague's list");
  await expectAccessibleAtBothWidths(rileyPage, "Colleagues with 1 unread");

  await colleagueRow(rileyPage, admin.name).click();
  await expect(rileyPage.getByRole("heading", { level: 1, name: admin.name })).toBeVisible();
  await expect(messageWith(rileyPage, toColleague)).toContainText(admin.name);
  const toAdmin = watchChatPush(adminPage, "/hubs/notifications", "message");
  await rileyPage.getByRole("textbox", { name: "Message" }).fill(fromColleague);
  await rileyPage.getByRole("textbox", { name: "Message" }).press("Enter");
  await expect(messageWith(rileyPage, fromColleague)).toContainText("You");

  await toAdmin.received();
  await expect(messageWith(adminPage, fromColleague)).toContainText(colleague.name, live);
  await expectSameWindow(adminPage, adminMark, "the administrator's conversation");
  await expectAccessibleAtBothWidths(adminPage, "a colleague conversation, administrator's side");
  await expectAccessibleAtBothWidths(rileyPage, "a colleague conversation, colleague's side");
});

// Deactivation, with the keyboard: the colleague's next request is refused at once, and their open page ends on the access-denied page
// by itself (no navigation) with its live connection closed, within about a minute. The administrator reads the conversation read only,
// sees the colleague under Deactivated, and History shows every step.
test("keyboard only: deactivating the colleague refuses them and leaves the conversation read only", async () => {
  // The colleague stays on the open conversation, its connection up.
  const rileyMark = await markWindow(rileyPage);
  expect(rileyHub.isClosed(), "the colleague's live connection is open").toBe(false);

  await adminPage.goto(`/admin/people/${rileyId}`);
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await tabTo(adminPage, adminPage.getByRole("button", { name: "Deactivate" }));
  await adminPage.keyboard.press("Enter");
  const dialog = adminPage.getByRole("dialog", { name: `Deactivate ${colleague.name}?` });
  await expect(dialog).toBeVisible();
  await expectNoAxeViolations(adminPage, "the deactivate dialog");
  await tabTo(adminPage, dialog.getByRole("button", { name: "Deactivate", exact: true }));
  await adminPage.keyboard.press("Enter");
  const deactivatedAt = Date.now();
  await expectFocusOn(adminPage, `${colleague.name} is deactivated. They will be signed out within a minute.`);
  await expect(adminPage.getByText("Deactivated", { exact: true })).toBeVisible();
  await expect(adminPage.getByRole("button", { name: "Reactivate" })).toBeVisible();
  await expectAccessibleAtBothWidths(adminPage, "a deactivated person's page");

  // The colleague's next request (a send) is refused at once. The send's own words say the conversation is no longer theirs; a send
  // does not re-check who is signed in, so the access-denied page follows from the next read (below).
  const answer = rileyPage.waitForResponse(
    (r) => r.request().method() === "POST" && /^\/api\/chat\/threads\/[^/]+\/messages$/.test(new URL(r.url()).pathname),
    live,
  );
  const rileyBox = rileyPage.getByRole("textbox", { name: "Message" });
  await rileyBox.fill(refusedSend);
  await rileyBox.press("Enter");
  expect((await answer).status(), "the deactivated colleague's send").toBe(403);
  await expect(rileyPage.getByText("This conversation is no longer available to you.")).toBeVisible();

  // The administrator: the colleague is no longer active, and the conversation is read only.
  await adminPage.goto("/chat");
  await expect(colleagueRow(adminPage, colleague.name)).toContainText("No longer active");
  await colleagueRow(adminPage, colleague.name).click();
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await expect(
    adminPage.getByText(
      `${colleague.name} is no longer active at your dealership. You can read your conversation but not send new messages.`,
    ),
  ).toBeVisible();
  await expect(messageWith(adminPage, fromColleague)).toBeVisible();
  await expect(messageWith(adminPage, refusedSend)).toHaveCount(0);
  await expect(adminPage.getByRole("textbox", { name: "Message" })).toHaveCount(0);
  await expectAccessibleAtBothWidths(adminPage, "a conversation with a colleague who is no longer active");

  await openPeople(adminPage);
  await expect(group(adminPage, "Deactivated (1)")).toContainText(colleague.name);
  await expect(group(adminPage, "Active (1)")).toContainText(admin.name);
  await expectAccessibleAtBothWidths(adminPage, "People with a Deactivated colleague");

  await adminPage.goto("/admin/history");
  await expect(adminPage.getByRole("heading", { level: 1, name: "History" })).toBeVisible();
  for (const sentence of [
    `${admin.name} invited ${colleague.name} as Salesperson at ${dealer.storeName}.`,
    `${admin.name} sent ${colleague.name}'s invitation again.`,
    `${admin.name} deactivated ${colleague.name}.`,
  ]) {
    await expect(adminPage.getByText(sentence, { exact: true })).toBeVisible();
  }
  await expectAccessibleAtBothWidths(adminPage, "History with People entries");

  // The colleague's page, untouched since the send: its next read is refused and the access-denied page replaces it by itself.
  const left = Math.max(1_000, signedOutWithin - (Date.now() - deactivatedAt));
  await expect(rileyPage.getByRole("heading", { level: 1, name: "You cannot use this page" })).toBeVisible({ timeout: left });
  await expect(rileyPage.getByRole("button", { name: "Sign out" })).toBeVisible();
  await expectSameWindow(rileyPage, rileyMark, "the colleague's page");
  // No live connection is left open: every /hubs/notifications socket the page's document opened (the one the conversation used and
  // any reconnection since) is closed. Whichever closed them, the page itself (its session ended on the refused read, which stops the
  // realtime connection) or the server's minute re-check, cannot be told apart here: the server's own close is proven by
  // NotificationsHubTests.Disabling_a_user_closes_live_connection_within_one_interval, not by this test.
  expect(hubSockets(rileyPage, "/hubs/notifications").opened, "the colleague's page opened a live connection").toBeGreaterThanOrEqual(1);
  await expect
    .poll(() => hubSockets(rileyPage, "/hubs/notifications").open, {
      message: "no live connection is left open for the colleague (closed by the page or the server)",
      timeout: Math.max(1_000, signedOutWithin - (Date.now() - deactivatedAt)),
    })
    .toBe(0);
  // Among them, by assertion, the connection the conversation used.
  expect(rileyHub.isClosed(), "the conversation's own live connection is closed").toBe(true);
  await expectAccessibleAtBothWidths(rileyPage, "the access-denied page");
});

// A deactivated person cannot sign in: password and code are right, and the account is refused.
test("the deactivated colleague cannot sign in again", async () => {
  await rileyPage.getByRole("button", { name: "Sign out" }).click();
  await expect(rileyPage.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await rileyPage.getByLabel("Email address").fill(riley.account.email);
  await rileyPage.getByLabel("Password").fill(riley.account.password);
  await rileyPage.getByRole("button", { name: "Sign in" }).click();
  await expect(rileyPage.getByRole("heading", { level: 1, name: "Enter your sign-in code" })).toBeVisible();
  const key = riley.account.key();
  if (key === undefined) throw new Error("The colleague's authenticator key was not kept.");
  await rileyPage.getByRole("textbox", { name: /^Code/ }).fill(await freshCode(key, riley.account.steps));
  await rileyPage.getByRole("button", { name: "Continue" }).click();
  await expect(rileyPage.getByText("This account cannot use DealerDynamo right now.")).toBeVisible();
  await expect(rileyPage.getByRole("navigation", { name: "Main menu" })).toHaveCount(0);
});

// The person page's Edit, with the keyboard: it opens in place with its heading focused, Cancel returns focus to Edit, and saving with
// nothing changed says so and sends nothing.
test("keyboard only: Edit opens in place, Cancel returns focus, an unchanged save sends nothing", async () => {
  await adminPage.goto(`/admin/people/${rileyId}`);
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  const edit = adminPage.getByRole("button", { name: "Edit", exact: true });
  await tabTo(adminPage, edit);
  await adminPage.keyboard.press("Enter");
  const heading = adminPage.getByRole("heading", { level: 2, name: `Edit ${colleague.name}` });
  await expect(heading).toBeFocused();
  await expect(adminPage.getByText(`Email address: ${colleague.email}. It cannot be changed.`)).toBeVisible();
  await expectAccessibleAtBothWidths(adminPage, "editing a person");
  await tabTo(adminPage, adminPage.getByRole("button", { name: "Cancel" }));
  await adminPage.keyboard.press("Enter");
  await expect(edit).toBeFocused();

  const writes: string[] = [];
  const onRequest = (request: { method(): string; url(): string }) => {
    if (request.method() !== "GET" && new URL(request.url()).pathname.startsWith("/api/admin/people")) writes.push(request.method());
  };
  adminPage.on("request", onRequest);
  await adminPage.keyboard.press("Enter");
  await expect(heading).toBeFocused();
  await tabTo(adminPage, adminPage.getByRole("button", { name: "Save changes" }));
  await adminPage.keyboard.press("Enter");
  await expectFocusOn(adminPage, "Nothing changed.");
  adminPage.off("request", onRequest);
  expect(writes, "no People write for an unchanged save").toEqual([]);
});

// Staff viewing as the dealer see People and a person read only: the menu has People, there is no invitation or change, and nothing is
// written.
test("staff viewing as the dealer see People read only and send no write", async () => {
  await startViewAs(staff, dealer, "End-to-end test: checking People while viewing as the dealer");
  const writes: string[] = [];
  const onRequest = (request: { method(): string; url(): string }) => {
    const path = new URL(request.url()).pathname;
    if (request.method() !== "GET" && path.startsWith("/api/")) writes.push(`${request.method()} ${path}`);
  };
  staff.on("request", onRequest);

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
  await menu.getByRole("link", { name: "People" }).click();
  await expect(staff.getByRole("heading", { level: 1, name: "People" })).toBeVisible();
  await expect(group(staff, "Active (1)")).toContainText(admin.name);
  await expect(group(staff, "Deactivated (1)")).toContainText(colleague.name);
  await expect(staff.getByRole("link", { name: "Invite a person" })).toHaveCount(0);
  await expectAccessibleAtBothWidths(staff, "People while viewing as the dealer");

  await staff.getByRole("link", { name: colleague.name }).click();
  await expect(staff.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await expect(staff.getByText("While staff are viewing as you, people can't be changed here.")).toBeVisible();
  // The person's card has no action at all (no Edit, Deactivate, Reactivate or Send again).
  const card = staff.getByRole("region", { name: colleague.name });
  await expect(card).toBeVisible();
  await expect(card.getByRole("button")).toHaveCount(0);
  await expect(viewAsBanner(staff)).toBeVisible();
  await expectAccessibleAtBothWidths(staff, "a person's page while viewing as the dealer");

  staff.off("request", onRequest);
  await stopViewAs(staff, dealer);
  expect(writes, "no /api write while viewing").toEqual([]);
});
