import { expect, test, type Browser, type BrowserContext, type Page } from "@playwright/test";
import { countHubPushes, expectAccessibleAtBothWidths, expectSameWindow, gotoWithHub, markWindow, runId, tabTo, watchHubPush, watchSockets } from "./support/chat";
import {
  afterRender,
  boxOf,
  dayPlus,
  dayVisitBegan,
  enterLeadFor,
  expectButtonsClearOfToasts,
  expectReadByPush,
  expectToastsBesideDialog,
  fakeNumber,
  inviteColleague,
  leftOn,
  openVisits,
  queueIds,
  queueRow,
  startVisitFor,
  storeClock,
  storeIdOf,
  toast,
  typeDay,
  watchReads,
  youAreUp,
} from "./support/crm";
import { acceptInvitationAs, dealerAdminSession, type DealerAdmin } from "./support/dealerAdmin";
import { changeTestDealerStatus, createTestDealer, uniqueId, type TestDealer } from "./support/dealers";
import { operatorStorageState } from "./support/operator";
import { signIn } from "./support/signIn";

// CRM showroom Task 9 (design section 9): the showroom floor on the real stack, one test dealer for the file. Its administrator invites a
// sales manager and two salespeople; each signs in once, in a context of their own (four dealership sign-ins, plus the setup project's
// operator sign-in), and stays signed in while the tests build on each other. Both salespeople join the up queue and the manager moves the
// second one up; the manager logs a walk-in with nobody named, so that salesperson's open page says "You're up" (the personal push, through
// the broker and the live connection) and nobody else's does; the other salesperson's Showroom page follows by itself; the visit is ended
// with an outcome; the customer comes back from their own page; and toasts never put an open dialog's buttons out of reach.
// Return visits (Task 5 of that work): while the customer is here, a second walk-in stops; the salesperson is told in their own page, the
// visit is handed to the next person up and taken back from the same dialog, and a walk-in whose answer was lost is one visit when it is sent again.
// In the list of open visits a manager hands a visit on once the page has asked, and repeated presses of Enter confirm nothing.
//
// Every name, address and number is made up (example.com, 555 numbers), and no step title holds a customer's details. Days are the store's
// (Eastern Time), read when they are needed, and a visit is looked for under the day it began, so the file may run across midnight.
// "You're up" lives in the page: between a toast and what becomes of it, that page is never loaded again.

test.describe.configure({ mode: "serial", timeout: 240_000 });
// No trace: a failure would keep invitation tokens, throwaway passwords and antiforgery tokens in test-results/.
test.use({ trace: "off" });

/** A push and one read. */
const live = { timeout: 15_000 };
/** A list read again after a push: the area waits up to 5 s for more pushes, and at most 15 s. */
const afterPush = { timeout: 25_000 };
/** How long a toast that does not stay is shown (`toastDuration`, src/ui/Toast). */
const ordinaryToast = 6000;
const hub = "/hubs/notifications";
const started = "crm.showroom.visit_started";
const ended = "crm.showroom.visit_ended";
const calledBack = "crm.showroom.visit_called";
const handed = "crm.showroom.visit_handed_over";

const run = runId();
const id = uniqueId();
const riley = { name: "Riley Sample", email: `e2e-riley-${id}@example.com` };
const avery = { name: "Avery Fictional", email: `e2e-avery-${id}@example.com` };
const morgan = { name: "Morgan Example", email: `e2e-morgan-${id}@example.com` };
const customer = { first: "Pat", last: "Sample", name: "Pat Sample", email: `pat.sample.${run}@example.com`, phone: fakeNumber() };
const outcome = "Will come back";

let dealer: TestDealer | undefined;
let storeId: string;
let customerId: string;
let firstVisit: string;
let firstDay: string;
const contexts: BrowserContext[] = [];
let staff: Page;
let morganPage: Page;
let rileyPage: Page;
let averyPage: Page;

const menu = (page: Page) => page.getByRole("navigation", { name: "Main menu" });
const heading = (page: Page, name: string) => page.getByRole("heading", { level: 1, name });
const dialog = (page: Page) => page.getByRole("dialog");
const queueStatus = (page: Page) => page.getByTestId("queue-status");
const hereHeading = (page: Page) => page.getByRole("heading", { level: 2, name: "In the showroom now" });
const radio = (page: Page, name: string | RegExp) => dialog(page).getByRole("radio", { name });
const field = (page: Page, name: string) => dialog(page).getByRole("textbox", { name: new RegExp(`^${name}`) });
const toShowroom = async (page: Page) => {
  await menu(page).getByRole("link", { name: "Showroom" }).click();
  await expect(heading(page, "Showroom")).toBeVisible();
};
/** Opens the walk-in dialog and chooses the customer, who is in the showroom: it stops. */
const findSomebodyHere = async (page: Page, who: { name: string; email: string }) => {
  await page.getByRole("button", { name: "Log a walk-in" }).click();
  await dialog(page).getByRole("searchbox", { name: /^Find the customer/ }).fill(who.email);
  await page.keyboard.press("Enter");
  await dialog(page).getByRole("button", { name: new RegExp(`^${who.name}`) }).click();
  await expect(dialog(page).getByRole("button", { name: "Show the visit" })).toBeVisible();
  await expect(dialog(page).getByRole("button", { name: "Log walk-in" })).toHaveCount(0);
};
const next = "Hand to the next person up";
const mine = "Take this customer myself";
/** The answer to the next walk-in this page logs. */
const walkInAnswer = (page: Page) => page.waitForResponse((r) => r.request().method() === "POST" && new URL(r.url()).pathname === "/api/showroom/visits");
/** Counts the writes `page` sends from now on to addresses that end with `path`. */
const writesOf = (page: Page, path: string) => {
  let sent = 0;
  page.on("request", (r) => {
    if (r.method() === "POST" && new URL(r.url()).pathname.endsWith(path)) sent += 1;
  });
  return () => sent;
};
/** When a watched push was heard. */
const heard = async (watch: { received(): Promise<void> }) => {
  await watch.received();
  return Date.now();
};

async function person(browser: Browser, who: { name: string; email: string }): Promise<Page> {
  // Reduced motion: a button's colour changes at once, so axe never judges one half way between two states.
  const context = await browser.newContext({ storageState: { cookies: [], origins: [] }, timezoneId: "America/New_York", reducedMotion: "reduce" });
  contexts.push(context);
  const page = await context.newPage();
  watchSockets(page);
  const { account }: DealerAdmin = await acceptInvitationAs(page, { ...who, landing: (p) => heading(p, "My day") });
  await signIn(page, account);
  return page;
}

test.beforeAll(async ({ browser }) => {
  // Four people sign in here; the file's own time does not count for a hook.
  test.setTimeout(240_000);
  const staffContext = await browser.newContext({ storageState: operatorStorageState });
  contexts.push(staffContext);
  staff = await staffContext.newPage();
  dealer = await createTestDealer(staff, "crm showroom");
  storeId = await storeIdOf(staff, dealer);

  const admin = await dealerAdminSession(browser, dealer);
  await inviteColleague(admin.page, { ...morgan, role: "Sales Manager" });
  await inviteColleague(admin.page, { ...riley, role: "Salesperson" });
  await inviteColleague(admin.page, { ...avery, role: "Salesperson" });
  await admin.context.close();
  morganPage = await person(browser, morgan);
  rileyPage = await person(browser, riley);
  averyPage = await person(browser, avery);
});

test.afterAll(async () => {
  if (dealer !== undefined && !staff.isClosed()) await changeTestDealerStatus(staff, dealer, "Close").catch(() => undefined);
  for (const context of contexts.reverse()) await context.close().catch(() => undefined);
});

test("two salespeople join the up queue and see no manager's buttons", async () => {
  // The store's day when the page drew it: at its midnight the page is drawn once more, for the new day.
  let day = storeClock().day;
  await toShowroom(morganPage);
  if (storeClock().day !== day) {
    day = storeClock().day;
    await morganPage.reload();
  }
  await expect(morganPage.getByText("Nobody is in the up queue.")).toBeVisible();
  await expect(morganPage.getByText("Nobody is available. A walk-in needs a named salesperson.")).toBeVisible();
  await expect(openVisits(morganPage)).toContainText("Nobody is in the showroom.");
  await expect(leftOn(morganPage, day)).toContainText("No visits from this day have ended.");
  await expectAccessibleAtBothWidths(morganPage, "the empty Showroom page");

  for (const [page, name, place] of [
    [rileyPage, riley.name, 1],
    [averyPage, avery.name, 2],
  ] as const) {
    await toShowroom(page);
    await page.getByRole("button", { name: "Join the queue" }).click();
    await expect(queueStatus(page)).toHaveText(`You joined the queue, at number ${String(place)}.`);
    await expect(queueRow(page, `${name} (you)`)).toContainText("Available");
    // The button that was pressed gave way to the one in its place, with the focus.
    await expect(page.getByRole("button", { name: "Leave the queue" })).toBeFocused();
    await expect(page.getByRole("button", { name: "Step away" })).toBeVisible();
    await expect(page.getByRole("button", { name: /^(Move|Remove)/ })).toHaveCount(0);
  }
  await expectAccessibleAtBothWidths(rileyPage, "the Showroom page for a salesperson in the queue");
});

test("the manager moves the second salesperson up with the keyboard", async () => {
  await morganPage.reload();
  await expect(queueRow(morganPage, avery.name).getByTestId("queue-place")).toHaveText("2");
  await morganPage.getByRole("button", { name: `Move up: ${avery.name}` }).focus();
  await morganPage.keyboard.press("Enter");
  await expect(queueStatus(morganPage)).toHaveText(`${avery.name} is now number 1 in the queue.`);
  await expect(queueRow(morganPage, avery.name).getByTestId("queue-place")).toHaveText("1");
  await expect(morganPage.getByText(`Next up: ${avery.name}`)).toBeVisible();
  // At the top there is no Move up: the same person's other button has the focus.
  await expect(morganPage.getByRole("button", { name: `Move down: ${avery.name}` })).toBeFocused();
  await expectAccessibleAtBothWidths(morganPage, "the Showroom page for a manager");
});

test("a walk-in for a new customer, logged with Enter, calls the salesperson who is next up and nobody else", async () => {
  await morganPage.getByRole("button", { name: "Log a walk-in" }).click();
  await expect(dialog(morganPage)).toHaveAccessibleName("Log a walk-in");
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog, finding a customer");
  await radio(morganPage, "New customer").check();
  await dialog(morganPage).getByRole("button", { name: "Log walk-in" }).click();
  await expect(dialog(morganPage).getByText("Enter a first or last name.")).toBeVisible();
  await expect(field(morganPage, "Last name")).toBeFocused();
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog with a name missing");

  // The arrow keys move the focus and the choice together.
  await radio(morganPage, "Fresh").focus();
  for (const [key, name] of [
    ["ArrowDown", "Be-back"],
    ["ArrowRight", "Appointment"],
    ["ArrowRight", "Fresh"],
  ] as const) {
    await morganPage.keyboard.press(key);
    await expect(radio(morganPage, name)).toBeFocused();
    await expect(radio(morganPage, name)).toBeChecked();
  }
  await expect(radio(morganPage, `Next up: ${avery.name}`)).toBeChecked();
  await field(morganPage, "First name").fill(customer.first);
  await field(morganPage, "Last name").fill(customer.last);
  await field(morganPage, "Phone").fill(customer.phone);
  await field(morganPage, "Email").fill(customer.email);

  // Both salespeople's pages are loaded now, so the other one's lists have just been read (see expectReadByPush).
  await gotoWithHub(averyPage, "/crm", hub);
  await expect(heading(averyPage, "My day")).toBeVisible();
  const reads = watchReads(rileyPage, "/open-visits");
  await gotoWithHub(rileyPage, "/crm/showroom", hub);
  await expect(openVisits(rileyPage)).toContainText("Nobody is in the showroom.");
  const mark = await markWindow(rileyPage);
  const before = reads.length;

  const averyCalled = watchHubPush(averyPage, hub, ["assigned"], started);
  const morganHeard = watchHubPush(morganPage, hub, ["notify"], started);
  const rileyHeard = heard(watchHubPush(rileyPage, hub, ["notify"], started));
  // The personal copy must reach nobody else. (A page would show no toast for it either, so the toast's absence alone does not say that.)
  const personal = {
    avery: countHubPushes(averyPage, hub, ["assigned"], started),
    morgan: countHubPushes(morganPage, hub, ["assigned"], started),
    riley: countHubPushes(rileyPage, hub, ["assigned"], started),
  };
  const answer = walkInAnswer(morganPage);
  await field(morganPage, "Email").press("Enter");
  const logged = await answer;
  expect(logged.status()).toBe(201);
  ({ visitId: firstVisit, customerId } = (await logged.json()) as { visitId: string; customerId: string });

  await averyCalled.received();
  await expect(youAreUp(averyPage)).toBeVisible(live);
  const calledAt = Date.now();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, `Walk-in logged for ${avery.name}.`)).toBeVisible();
  await expect(hereHeading(morganPage)).toBeFocused();
  await expect(openVisits(morganPage)).toContainText(customer.name);
  await expect(openVisits(morganPage)).toContainText(`With ${avery.name}`);
  // The taker is at the bottom, with a customer.
  await expect(queueRow(morganPage, avery.name)).toContainText("With a customer");
  await expect(queueRow(morganPage, avery.name).getByTestId("queue-place")).toHaveText("2");
  firstDay = await dayVisitBegan(morganPage, storeId, firstVisit);

  // The manager who logged it, and the other salesperson, heard of the visit and are not called.
  await morganHeard.received();
  await afterRender(morganPage);
  await expect(youAreUp(morganPage)).toHaveCount(0);
  const heardAt = await rileyHeard;
  await afterRender(rileyPage);
  await expect(youAreUp(rileyPage)).toHaveCount(0);

  // The other salesperson's page follows by itself, because of the push.
  await expectReadByPush(reads, before, heardAt, "the list of open visits");
  await expect(openVisits(rileyPage)).toContainText(customer.name, afterPush);
  await expect(queueRow(rileyPage, avery.name)).toContainText("With a customer", afterPush);
  await expect(rileyPage.getByText(`Next up: ${riley.name}`)).toBeVisible();
  await expectSameWindow(rileyPage, mark, "the other salesperson's Showroom page");
  await expect(youAreUp(rileyPage)).toHaveCount(0);
  await expectAccessibleAtBothWidths(rileyPage, "the Showroom page with somebody in the showroom");

  // An ordinary toast has gone by now; the call stays until it is answered.
  await expect(toast(morganPage, `Walk-in logged for ${avery.name}.`)).toHaveCount(0, live);
  await expect.poll(() => Date.now() - calledAt, { message: "longer than an ordinary toast is shown", timeout: ordinaryToast * 2 }).toBeGreaterThan(ordinaryToast + 1000);
  await expect(youAreUp(averyPage)).toHaveCount(1);
  // More than 7 s after the salesperson's own copy came, no other page has been sent one, and nobody else is called.
  expect(personal.avery(), "personal pushes to the salesperson").toBe(1);
  expect(personal.morgan(), "personal pushes to the manager who logged it").toBe(0);
  expect(personal.riley(), "personal pushes to the other salesperson").toBe(0);
  await expect(youAreUp(morganPage)).toHaveCount(0);
  await expect(youAreUp(rileyPage)).toHaveCount(0);
  await expectAccessibleAtBothWidths(averyPage, "My day with You're up");
  await expectAccessibleAtBothWidths(morganPage, "the manager's Showroom page with somebody in the showroom");
});

test("the salesperson reaches the toast with Tab and follows it to the showroom", async () => {
  const link = youAreUp(averyPage).getByRole("link", { name: "Open the showroom" });
  await tabTo(averyPage, link);
  await averyPage.keyboard.press("Enter");
  await expect(averyPage).toHaveURL(/\/crm\/showroom$/);
  await expect(heading(averyPage, "Showroom")).toBeFocused();
  await expect(youAreUp(averyPage)).toHaveCount(0);
  await expect(openVisits(averyPage)).toContainText(customer.name);
});

test("a customer who is in the showroom is not logged again, and with nobody available somebody must be named", async () => {
  await rileyPage.getByRole("button", { name: "Step away" }).click();
  await expect(queueStatus(rileyPage)).toHaveText("You are marked as away.");
  await expect(rileyPage.getByRole("button", { name: "I'm back" })).toBeFocused();

  await morganPage.getByRole("button", { name: "Log a walk-in" }).click();
  await expect(dialog(morganPage).getByText("Nobody is available. A walk-in needs a named salesperson.")).toBeVisible();
  await expect(radio(morganPage, "Someone else")).toBeChecked();
  // The arrow keys reach "Next up", which says why it cannot be chosen, and choose nothing.
  await radio(morganPage, "Someone else").focus();
  await morganPage.keyboard.press("ArrowUp");
  await expect(radio(morganPage, "Next up")).toBeFocused();
  await expect(radio(morganPage, "Next up")).not.toBeChecked();
  await expect(radio(morganPage, "Someone else")).toBeChecked();
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog with nobody available");

  await dialog(morganPage).getByRole("searchbox", { name: /^Find the customer/ }).fill(customer.email);
  await morganPage.keyboard.press("Enter");
  await dialog(morganPage).getByRole("button", { name: new RegExp(`^${customer.name}`) }).click();
  await expect(dialog(morganPage).getByRole("button", { name: "Choose another customer" })).toBeFocused();
  await expect(dialog(morganPage).getByText(new RegExp(`${avery.name} has been with this customer since `))).toBeVisible();
  await expect(dialog(morganPage).getByRole("button", { name: "Log walk-in" })).toHaveCount(0);
  expect(morganPage.url()).toMatch(/\/crm\/showroom$/);
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog for somebody who is here already");
  await dialog(morganPage).getByRole("button", { name: "Show the visit" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(morganPage.getByRole("button", { name: `End visit: ${customer.name}` })).toBeFocused();
});

test("a salesperson who greets a customer who is here tells their salesperson, whose own page says so", async () => {
  // Both dialogs are open before anybody is told: the second press must come within the minute.
  await findSomebodyHere(rileyPage, customer);
  await findSomebodyHere(morganPage, customer);
  const tell = `Tell ${avery.name} the customer is waiting`;
  // Somebody who is not a manager tells first; they may take the customer at once.
  await expect(dialog(rileyPage).getByRole("button", { name: mine })).toBeVisible();
  // The handover has its place from the start, and says what it waits for.
  const handOn = dialog(rileyPage).getByRole("button", { name: next });
  await expect(handOn).toHaveAttribute("aria-disabled", "true");
  await expect(handOn).toHaveAccessibleDescription(`Tell ${avery.name} first. Two minutes later you can hand the customer to the next person up.`);
  await expect(dialog(morganPage).getByRole("button", { name: next })).toBeVisible();
  await expect(dialog(morganPage).getByRole("button", { name: next })).not.toHaveAttribute("aria-disabled");
  await expect(youAreUp(averyPage)).toHaveCount(0);

  const averyHeard = watchHubPush(averyPage, hub, ["assigned"], calledBack);
  const pushes = {
    avery: countHubPushes(averyPage, hub, ["assigned", "notify", "handedOver"], calledBack),
    morgan: countHubPushes(morganPage, hub, ["assigned", "notify", "handedOver"], calledBack),
    riley: countHubPushes(rileyPage, hub, ["assigned", "notify", "handedOver"], calledBack),
  };
  await dialog(rileyPage).getByRole("button", { name: tell }).click();
  await averyHeard.received();
  await expect(youAreUp(averyPage)).toHaveCount(1, live);
  await expect(dialog(rileyPage).getByText(new RegExp(`^${avery.name} was told at \\d{1,2}:\\d{2} [AP]M\\.$`))).toBeVisible();
  await expect(handOn).toHaveAttribute("aria-disabled", "true");
  await expect(handOn).toHaveAccessibleDescription(/^You can hand the customer to the next person up at \d{1,2}:\d{2} [AP]M\.$/);

  // The manager asks a moment later: nothing is sent a second time, and the page says why.
  await dialog(morganPage).getByRole("button", { name: tell }).click();
  await expect(dialog(morganPage).getByText(`${avery.name} was already told in the last minute.`)).toBeVisible();
  await expectAccessibleAtBothWidths(rileyPage, "the walk-in dialog once the salesperson was told");
  await expectAccessibleAtBothWidths(averyPage, "the Showroom page of a salesperson who is called back");
  await dialog(rileyPage).getByRole("button", { name: "Cancel" }).click();
  await dialog(morganPage).getByRole("button", { name: "Cancel" }).click();
  await expect(youAreUp(averyPage)).toHaveCount(1);
  expect([pushes.avery(), pushes.morgan(), pushes.riley()], "pushes of the call to the salesperson, the manager and the colleague").toEqual([1, 0, 0]);
});

test("a manager hands the visit to the next person up, and both salespeople are told", async () => {
  await rileyPage.getByRole("button", { name: "I'm back" }).click();
  await expect(queueStatus(rileyPage)).toHaveText("You are back in the queue.");
  await expect(rileyPage.getByRole("button", { name: "Step away" })).toBeFocused();
  await expect(youAreUp(averyPage)).toHaveCount(1);

  await findSomebodyHere(morganPage, customer);
  await expect(dialog(morganPage).getByText(`Next up: ${riley.name}`)).toBeVisible(afterPush);
  const rileyHeard = watchHubPush(rileyPage, hub, ["assigned"], handed);
  const averyHeard = watchHubPush(averyPage, hub, ["handedOver"], handed);
  const managers = countHubPushes(morganPage, hub, ["assigned", "handedOver"], handed);
  const morganHeard = watchHubPush(morganPage, hub, ["notify"], handed);
  await dialog(morganPage).getByRole("button", { name: next }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, `${customer.name}'s visit is now with ${riley.name}.`)).toBeVisible();
  await expect(morganPage.getByRole("button", { name: `End visit: ${customer.name}` })).toBeFocused();
  await expect(openVisits(morganPage)).toContainText(`With ${riley.name}`);

  await rileyHeard.received();
  await expect(youAreUp(rileyPage)).toHaveCount(1, live);
  await averyHeard.received();
  await expect(toast(averyPage, `${customer.name}'s visit was handed to ${riley.name}.`)).toBeVisible(live);
  await expect(youAreUp(averyPage)).toHaveCount(0);
  await expect(queueRow(morganPage, riley.name)).toContainText("With a customer", afterPush);
  await expect(queueRow(morganPage, avery.name)).toContainText("Available");
  await morganHeard.received();
  await afterRender(morganPage);
  await expect(youAreUp(morganPage)).toHaveCount(0);
  expect(managers(), "personal pushes to the manager who did it").toBe(0);
  await expectAccessibleAtBothWidths(rileyPage, "the Showroom page of a salesperson who was handed a visit");
});

test("a customer typed as new who is here is stopped by the server", async () => {
  // Under another name, so that nothing on the page can tell: only the email is theirs, and only the server compares it.
  await expect(openVisits(morganPage)).toContainText(customer.name);
  await morganPage.getByRole("button", { name: "Log a walk-in" }).click();
  await radio(morganPage, "New customer").check();
  await field(morganPage, "First name").fill("Jamie");
  await field(morganPage, "Email").fill(customer.email);
  await expect(dialog(morganPage).getByText(`Next up: ${avery.name}`)).toBeVisible(afterPush);
  await expect(dialog(morganPage).getByRole("button", { name: "Show the visit" })).toHaveCount(0);
  const answer = walkInAnswer(morganPage);
  await dialog(morganPage).getByRole("button", { name: "Log walk-in" }).click();
  const refused = await answer;
  expect(refused.status()).toBe(409);
  const problem = (await refused.json()) as { type?: string; visitId?: string };
  expect(problem.type).toMatch(/\/customer-already-in-showroom$/);
  expect(problem.visitId?.toLowerCase()).toBe(firstVisit.toLowerCase());
  await expect(dialog(morganPage).getByText(new RegExp(`${riley.name} has been with this customer since `))).toBeVisible();
  await expect(dialog(morganPage).getByText(`They are already a customer: ${customer.name}.`)).toBeVisible();
  await expect(dialog(morganPage).getByRole("button", { name: `Tell ${riley.name} the customer is waiting` })).toBeFocused();
  await expect(dialog(morganPage).getByRole("button", { name: "Log walk-in" })).toHaveCount(0);
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog the server stopped");
  await dialog(morganPage).getByRole("button", { name: "Show the visit" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(morganPage.getByRole("button", { name: /^End visit: / })).toHaveCount(1);
});

test("a salesperson who greets a colleague's customer takes them from the dialog, and the customer's history names everybody", async () => {
  // The list offers it to nobody: not to a colleague, not to whose visit it is, not to a manager, who hands on.
  await expect(openVisits(averyPage)).toContainText(`With ${riley.name}`, afterPush);
  const handOn = (page: Page) => page.getByRole("button", { name: `${next}: ${customer.name}` });
  await expect(handOn(morganPage)).toBeVisible();
  await expect(handOn(averyPage)).toHaveCount(0);
  for (const page of [averyPage, rileyPage, morganPage]) {
    await expect(page.getByRole("button", { name: `End visit: ${customer.name}` })).toBeVisible();
    await expect(page.getByRole("button", { name: /^Take this customer/ })).toHaveCount(0);
  }

  // The walk-in is stopped, and the stop offers it.
  await findSomebodyHere(averyPage, customer);
  await expect(dialog(averyPage).getByText(new RegExp(`${riley.name} has been with this customer since `))).toBeVisible();
  const take = dialog(averyPage).getByRole("button", { name: mine });
  await expect(take).not.toHaveAttribute("aria-disabled");
  const rileyHeard = watchHubPush(rileyPage, hub, ["handedOver"], handed);
  const handovers = writesOf(averyPage, "/handover");
  await take.click();
  await expect(dialog(averyPage)).toBeHidden();
  expect(handovers(), "handovers sent").toBe(1);
  await expect(toast(averyPage, `${customer.name}'s visit is now with ${avery.name}.`)).toBeVisible();
  await expect(averyPage.getByRole("button", { name: `End visit: ${customer.name}` })).toBeFocused();
  await expect(openVisits(averyPage)).toContainText(`With ${avery.name}`);
  await rileyHeard.received();
  await expect(toast(rileyPage, `${customer.name}'s visit was handed to ${avery.name}.`)).toBeVisible(live);
  await expect(youAreUp(rileyPage)).toHaveCount(0);
  await afterRender(averyPage);
  await expect(youAreUp(averyPage)).toHaveCount(0);
  await expect(queueRow(averyPage, avery.name)).toContainText("With a customer", afterPush);
  await expect(queueRow(averyPage, riley.name)).toContainText("Available", afterPush);
  await expectAccessibleAtBothWidths(averyPage, "the Showroom page of a salesperson who took a visit");

  // The notes are stored with ids; the page shows the names.
  await morganPage.goto(`/crm/customers/${customerId}`);
  await expect(heading(morganPage, customer.name)).toBeVisible();
  for (const line of [
    `${riley.name} asked ${avery.name} to come back to the customer.`,
    `The visit was handed from ${avery.name} to ${riley.name}.`,
    `The visit was handed from ${riley.name} to ${avery.name}.`,
  ]) {
    await expect(morganPage.getByText(line)).toHaveCount(1);
  }
  await expect(morganPage.getByText(/\{user:/)).toHaveCount(0);
  await toShowroom(morganPage);
});

test("the salesperson ends the visit with an outcome, and the other pages follow", async () => {
  await averyPage.getByRole("button", { name: `End visit: ${customer.name}` }).click();
  await expect(dialog(averyPage)).toHaveAccessibleName("End visit");
  await dialog(averyPage).getByRole("button", { name: "End visit" }).click();
  await expect(dialog(averyPage).getByText("Say how the visit ended.")).toBeVisible();
  await expect(field(averyPage, "Outcome")).toBeFocused();
  await expectAccessibleAtBothWidths(averyPage, "the End visit dialog with no outcome");
  await dialog(averyPage).getByRole("button", { name: outcome }).click();
  await expect(field(averyPage, "Outcome")).toHaveValue(outcome);

  const reads = watchReads(rileyPage, "/open-visits");
  await gotoWithHub(rileyPage, "/crm/showroom", hub);
  await expect(openVisits(rileyPage)).toContainText(customer.name);
  const mark = await markWindow(rileyPage);
  const before = reads.length;
  const rileyHeard = heard(watchHubPush(rileyPage, hub, ["notify"], ended));
  await field(averyPage, "Outcome").press("Enter");
  await expect(dialog(averyPage)).toBeHidden();
  await expect(toast(averyPage, "Visit ended.")).toBeVisible();
  await expect(hereHeading(averyPage)).toBeFocused();
  await expect(openVisits(averyPage)).toContainText("Nobody is in the showroom.");
  await expect(queueRow(averyPage, avery.name)).toContainText("Available");

  await expectReadByPush(reads, before, await rileyHeard, "the list of open visits");
  await expect(openVisits(rileyPage)).toContainText("Nobody is in the showroom.", afterPush);
  await expect(queueRow(rileyPage, avery.name)).toContainText("Available", afterPush);
  // It is listed under the day it began, which is the day shown unless the run passed midnight.
  for (const page of [averyPage, rileyPage]) {
    if (firstDay !== storeClock().day) await typeDay(page.getByLabel("Day", { exact: true }), firstDay);
    await expect(leftOn(page, firstDay)).toContainText(customer.name, afterPush);
    await expect(leftOn(page, firstDay)).toContainText(outcome);
  }
  await expectSameWindow(rileyPage, mark, "the other salesperson's Showroom page");
  await expectAccessibleAtBothWidths(averyPage, "the Showroom page with a visit that ended");
});

test("a walk-in whose answer is lost is one visit when it is sent again", async () => {
  // Only a name: nothing the server could know the person by, so the retry key alone keeps it to one visit.
  const person = { first: "Taylor", last: `Placeholder ${run}` };
  await expect(openVisits(morganPage)).toContainText("Nobody is in the showroom.", afterPush);
  await expect(queueRow(morganPage, avery.name)).toContainText("Available", afterPush);
  await morganPage.getByRole("button", { name: "Log a walk-in" }).click();
  await radio(morganPage, "New customer").check();
  await field(morganPage, "First name").fill(person.first);
  await field(morganPage, "Last name").fill(person.last);
  const taker = /^Next up: (.+)$/.exec((await dialog(morganPage).getByText(/^Next up: /).textContent()) ?? "")?.[1];
  const takerPage = taker === avery.name ? averyPage : rileyPage;
  expect([avery.name, riley.name]).toContain(taker);
  const personal = countHubPushes(takerPage, hub, ["assigned"], started);

  // The server logs it, and its answer never comes back.
  const sent: { clientKey?: unknown }[] = [];
  let first: { visitId?: unknown; replayed?: unknown } = {};
  const visits = (url: URL) => url.pathname === "/api/showroom/visits";
  await morganPage.route(visits, async (route) => {
    // Read while the request is held: afterwards Chromium does not show what it carried.
    sent.push(route.request().postDataJSON() as { clientKey?: unknown });
    if (sent.length > 1) {
      await route.continue();
      return;
    }
    const answer = await route.fetch();
    expect(answer.status()).toBe(201);
    first = (await answer.json()) as typeof first;
    await route.abort("connectionreset");
  });
  await dialog(morganPage).getByRole("button", { name: "Log walk-in" }).click();
  await expect(dialog(morganPage).getByText("We could not tell whether the walk-in was logged.")).toBeVisible(live);
  await expect(dialog(morganPage).getByText("The list was read again. You can press Log walk-in again: the visit is not logged twice.")).toBeVisible(live);
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog after an answer that never came");

  const answer = walkInAnswer(morganPage);
  await dialog(morganPage).getByRole("button", { name: "Log walk-in" }).click();
  const again = await answer;
  expect(again.status()).toBe(201);
  const second = (await again.json()) as typeof first;
  expect(first.replayed).toBe(false);
  expect(second).toMatchObject({ visitId: first.visitId, replayed: true });
  expect(typeof sent[0]?.clientKey).toBe("string");
  expect(sent).toHaveLength(2);
  expect(sent[1]).toEqual(sent[0]);
  await morganPage.unroute(visits);
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, `Walk-in logged for ${taker ?? ""}.`)).toBeVisible();
  await expect(openVisits(morganPage).getByRole("listitem").filter({ hasText: person.last })).toHaveCount(1);
  await expect(youAreUp(takerPage)).toHaveCount(1, live);

  // Ended, so that the tests after this one find an empty showroom; "You're up" goes with it. By then a second copy would have come.
  const over = watchHubPush(takerPage, hub, ["notify"], ended);
  await morganPage.getByRole("button", { name: `End visit: ${person.first} ${person.last}` }).click();
  await dialog(morganPage).getByRole("button", { name: "Left without buying" }).click();
  await dialog(morganPage).getByRole("button", { name: "End visit" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await over.received();
  await expect(youAreUp(takerPage)).toHaveCount(0, live);
  expect(personal(), "personal pushes to the salesperson").toBe(1);
});

test("another day is typed with the keyboard; one that has not come is refused", async () => {
  const day = averyPage.getByLabel("Day", { exact: true });
  const yesterday = dayPlus(storeClock().day, -1);
  if (firstDay !== yesterday) {
    await typeDay(day, yesterday);
    await expect(leftOn(averyPage, yesterday)).toContainText("No visits from this day have ended.");
  }
  // Two days ahead, so it is still ahead if midnight passes now.
  const ahead = dayPlus(storeClock().day, 2);
  await typeDay(day, ahead);
  await expect(averyPage.getByText("Choose a day up to today.")).toBeVisible();
  await expect(leftOn(averyPage, ahead)).toHaveCount(0);
  await expectAccessibleAtBothWidths(averyPage, "the Showroom page with a day that has not come");
  await typeDay(day, firstDay);
  await expect(averyPage.getByText("Choose a day up to today.")).toHaveCount(0);
  await expect(leftOn(averyPage, firstDay)).toContainText(customer.name);
});

test("a walk-in from the customer's own page calls the named salesperson beside an open dialog, which does not move", async () => {
  await averyPage.setViewportSize({ width: 1024, height: 768 });
  // A dialog shorter than the window.
  await averyPage.getByRole("button", { name: "Log a walk-in" }).click();
  const averyDialog = dialog(averyPage);
  await expect(averyDialog).toHaveAccessibleName("Log a walk-in");
  await expect(radio(averyPage, "Find a customer")).toBeChecked();
  await expect(averyPage.locator("[data-toast-id]")).toHaveCount(0, live);
  const before = await boxOf(averyDialog);

  await gotoWithHub(morganPage, `/crm/customers/${customerId}`, hub);
  await expect(heading(morganPage, customer.name)).toBeVisible();
  await expect(morganPage.getByRole("button", { name: "Log a showroom visit" })).toBeVisible();
  await expectAccessibleAtBothWidths(morganPage, "the page of a customer who is not in the showroom");
  await morganPage.getByRole("button", { name: "Log a showroom visit" }).click();
  await expect(dialog(morganPage)).toHaveAccessibleName("Log a walk-in");
  await expect(dialog(morganPage).getByRole("searchbox")).toHaveCount(0);
  await expect(dialog(morganPage)).toContainText(customer.name);
  await radio(morganPage, "Someone else").check();
  await dialog(morganPage).getByLabel(/^Who is with the customer/).selectOption({ label: avery.name });
  // Today's appointments have been checked, so it can be saved.
  await expect(dialog(morganPage).getByRole("button", { name: "Log walk-in" })).not.toHaveAttribute("aria-disabled");
  await expectAccessibleAtBothWidths(morganPage, "the walk-in dialog on a customer's page");
  const called = watchHubPush(averyPage, hub, ["assigned"], started);
  await dialog(morganPage).getByRole("button", { name: "Log walk-in" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, `Walk-in logged for ${avery.name}.`)).toBeVisible();
  const link = morganPage.getByRole("link", { name: "In the showroom now" });
  await expect(link).toBeFocused();
  await expectAccessibleAtBothWidths(morganPage, "the page of a customer who is in the showroom");

  await called.received();
  await expect(youAreUp(averyPage)).toHaveCount(1, live);
  await expectToastsBesideDialog(averyPage, averyDialog, "the first toast");
  expect(await boxOf(averyDialog), "the dialog did not move when the toast came").toEqual(before);
  await link.click();
  await expect(heading(morganPage, "Showroom")).toBeFocused();
  await expect(openVisits(morganPage)).toContainText(customer.name);
});

test("one, two and three toasts leave a dialog's buttons within reach at 1024 x 768, and one goes when its visit ends", async () => {
  const averyDialog = dialog(averyPage);
  await radio(averyPage, "New customer").check();
  await field(averyPage, "First name").fill("Casey");
  await field(averyPage, "Last name").fill("Placeholder");
  const foot = ["Cancel", "Log walk-in"];
  const averyId = (await queueIds(morganPage, storeId)).get(avery.name) ?? "";
  /** At 1024 px the toasts stand beside the dialog; in a narrower window they lie over it, and its buttons can be scrolled clear. */
  const checkToasts = async (what: string) => {
    await averyPage.setViewportSize({ width: 1024, height: 768 });
    await expectToastsBesideDialog(averyPage, averyDialog, what);
    await expectButtonsClearOfToasts(averyPage, averyDialog, foot, what);
    await averyPage.setViewportSize({ width: 900, height: 768 });
    await expectButtonsClearOfToasts(averyPage, averyDialog, foot, `${what} in a narrower window`);
    await averyPage.setViewportSize({ width: 1024, height: 768 });
  };
  await checkToasts("one toast");
  for (const [n, firstName] of [
    [2, "Robin"],
    [3, "Drew"],
  ] as const) {
    const called = watchHubPush(averyPage, hub, ["assigned"], started);
    await startVisitFor(morganPage, { storeId, salespersonId: averyId, firstName, lastName: "Sample", email: `${firstName.toLowerCase()}.sample.${run}@example.com` });
    await called.received();
    await expect(youAreUp(averyPage)).toHaveCount(n, live);
    await checkToasts(`${String(n)} toasts`);
  }
  // The same with a dialog shorter than the window. What was typed is kept meanwhile.
  await radio(averyPage, "Find a customer").check();
  await checkToasts("3 toasts and a short dialog");
  await radio(averyPage, "New customer").check();
  await expect(field(averyPage, "First name")).toHaveValue("Casey");
  await expectAccessibleAtBothWidths(averyPage, "a dialog beside three toasts");
  await averyPage.setViewportSize({ width: 1024, height: 768 });

  // The manager ends the first of the three visits: its toast goes by itself, and nothing else changes.
  const toastIds = async () => Promise.all((await youAreUp(averyPage).all()).map((item) => item.getAttribute("data-toast-id")));
  // In the order the visits were logged, so the first is the customer's.
  const called = await toastIds();
  expect(new Set(called).size).toBe(3);
  const over = watchHubPush(averyPage, hub, ["notify"], ended);
  await morganPage.getByRole("button", { name: `End visit: ${customer.name}` }).click();
  await dialog(morganPage).getByRole("button", { name: "Left without buying" }).click();
  await dialog(morganPage).getByRole("button", { name: "End visit" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await over.received();
  await expect(youAreUp(averyPage)).toHaveCount(2, live);
  expect(await toastIds(), "the toasts of the two visits still open").toEqual(called.slice(1));
  await expect(averyDialog).toBeVisible();
  await expect(field(averyPage, "Last name")).toHaveValue("Placeholder");

  // A toast's link is pressed above the dialog: on this page already, so the toast goes and the dialog stays as it is.
  await youAreUp(averyPage).first().getByText("Open the showroom").click();
  await expect(youAreUp(averyPage)).toHaveCount(1);
  await expect(averyDialog).toBeVisible();
  await expect(field(averyPage, "First name")).toHaveValue("Casey");
  await expect(averyDialog.locator(":focus").or(averyDialog.and(averyPage.locator(":focus")))).toHaveCount(1);
  await averyDialog.getByRole("button", { name: "Cancel" }).click();
  await expect(averyDialog).toBeHidden();
  await expect(averyPage.getByRole("button", { name: "Log a walk-in" })).toBeFocused();
});

test("in the list the manager is asked before a visit is handed on, and repeated presses of Enter hand nothing over", async () => {
  // Two of the second salesperson's visits are open; the first salesperson is next up.
  const visitor = "Robin Sample";
  const row = openVisits(morganPage).getByRole("listitem").filter({ hasText: visitor });
  const other = openVisits(morganPage).getByRole("listitem").filter({ hasText: "Drew Sample" });
  await expect(row).toContainText(`With ${avery.name}`, afterPush);
  await expect(other).toContainText(`With ${avery.name}`, afterPush);
  const handOn = row.getByRole("button", { name: `${next}: ${visitor}` });
  const asked = dialog(morganPage);
  const confirm = asked.getByRole("button", { name: "Hand over" });
  const handovers = writesOf(morganPage, "/handover");

  await handOn.focus();
  for (let i = 0; i < 3; i += 1) await morganPage.keyboard.press("Enter");
  await expect(asked).toHaveAccessibleName(next);
  await expect(asked).toHaveAccessibleDescription(`${visitor}, with ${avery.name}.`);
  await expect(confirm).toHaveAccessibleDescription(`Next up: ${riley.name}`, afterPush);
  await expect(asked).toBeFocused();
  await expect(confirm).not.toBeFocused();
  await expectAccessibleAtBothWidths(morganPage, "the dialog that asks before a visit is handed on");
  await asked.getByRole("button", { name: "Cancel" }).click();
  await expect(asked).toBeHidden();
  await expect(hereHeading(morganPage)).toBeFocused();
  await expect(row).toContainText(`With ${avery.name}`);
  expect(handovers(), "handovers sent before anybody confirmed").toBe(0);

  await handOn.press("Enter");
  await expect(asked).toHaveAccessibleDescription(`${visitor}, with ${avery.name}.`);
  await expect(youAreUp(rileyPage)).toHaveCount(0);
  const rileyHeard = watchHubPush(rileyPage, hub, ["assigned"], handed);
  const averyHeard = watchHubPush(averyPage, hub, ["handedOver"], handed);
  await confirm.click();
  await expect(asked).toBeHidden();
  await expect(toast(morganPage, `${visitor}'s visit is now with ${riley.name}.`)).toBeVisible();
  await expect(hereHeading(morganPage)).toBeFocused();
  await expect(row).toContainText(`With ${riley.name}`);
  await expect(other).toContainText(`With ${avery.name}`);
  expect(handovers(), "handovers sent").toBe(1);
  await rileyHeard.received();
  await expect(youAreUp(rileyPage)).toHaveCount(1, live);
  await averyHeard.received();
  await expect(toast(averyPage, `${visitor}'s visit was handed to ${riley.name}.`)).toBeVisible(live);
  await expect(queueRow(morganPage, riley.name)).toContainText("With a customer", afterPush);
});

test("the manager removes a salesperson from the queue", async () => {
  await morganPage.getByRole("button", { name: `Remove: ${riley.name}` }).click();
  await expect(dialog(morganPage)).toHaveAccessibleName(`Remove ${riley.name} from the queue?`);
  await expectAccessibleAtBothWidths(morganPage, "the dialog that removes somebody from the queue");
  await dialog(morganPage).getByRole("button", { name: "Remove" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, `${riley.name} was removed from the queue.`)).toBeVisible();
  await expect(queueRow(morganPage, riley.name)).toHaveCount(0);
  await expect(morganPage.getByRole("button", { name: `Remove: ${avery.name}` })).toBeFocused();
});

test("a lead's page offers the visit too", async () => {
  const leadId = await enterLeadFor(morganPage, { storeId, firstName: customer.first, lastName: customer.last, email: customer.email });
  await morganPage.goto(`/crm/leads/${leadId}`);
  await expect(heading(morganPage, customer.name)).toBeVisible();
  await expect(morganPage.getByRole("button", { name: "Log a showroom visit" })).toBeVisible();
  await expectAccessibleAtBothWidths(morganPage, "a lead's page with Log a showroom visit");
});
