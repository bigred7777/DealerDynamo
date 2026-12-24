import { expect, test, type BrowserContext, type Page } from "@playwright/test";
import { expectAccessibleAtBothWidths, gotoWithHub, runId, watchHubPush, watchSockets } from "./support/chat";
import {
  afterRender,
  appointmentSlot,
  dashboardFigure,
  dayPlus,
  fakeNumber,
  giveStoreSenders,
  inviteColleague,
  keptStoreKeys,
  leadFact,
  myDaySection,
  sendInboundText,
  shortDay,
  storeClock,
  storeIdOf,
  textWindow,
  toast,
} from "./support/crm";
import { acceptInvitationAs, dealerAdminSession, type DealerAdmin } from "./support/dealerAdmin";
import { changeTestDealerStatus, createTestDealer, uniqueId, type TestDealer } from "./support/dealers";
import { operatorStorageState } from "./support/operator";
import { signIn } from "./support/signIn";

// CRM daily work Task 17 (design section 9): the CRM area on the real stack, one test dealer for the file. Staff create it and give its
// store an email and a text sender (the staff operation; sending checks the sender before consent). Its administrator invites a
// salesperson, a sales manager and an office person; each signs in once, in a context of their own (four dealership sign-ins, plus the
// setup project's operator sign-in), and stays signed in while the tests build on each other. The manager enters a lead by hand (routing
// gives it to nobody, so it is theirs: Task 6A) and assigns it to the salesperson, whose open page gets the toast; the salesperson texts
// (refused for consent, then queued or refused for quiet hours by the store's clock), emails, gets an inbound reply (a signed webhook
// with the local stack's generated key), logs a call, adds and completes a task, books, confirms and marks an appointment; the manager
// closes the lead and reads the dashboard. No message reaches a provider: a test dealer's channels are never live, so the worker holds
// every send as "Not sent" with the store's line. The test dealer is closed at the end.
//
// Every name, address and number is made up (example.com, 555 numbers). No step title holds a customer's details. Times are the
// store's (Eastern Time): "today" is the store's day, and the steps that depend on the time of day say what they expect at any hour.

test.describe.configure({ mode: "serial", timeout: 240_000 });
// No trace: a failure would keep invitation tokens, throwaway passwords and antiforgery tokens in test-results/.
test.use({ trace: "off" });

/** A push and one read. */
const live = { timeout: 15_000 };
/** A list re-read after a push: the area waits up to 5 s for more pushes, and at most 15 s. */
const afterPush = { timeout: 25_000 };
/** The worker's decision about a send, shown when the history is read again (the composer re-reads it after 10 s and 60 s). */
const afterWorker = { timeout: 75_000 };
const hub = "/hubs/notifications";

const run = runId();
const id = uniqueId();
const riley = { name: "Riley Sample", email: `e2e-riley-${id}@example.com` };
const morgan = { name: "Morgan Example", email: `e2e-morgan-${id}@example.com` };
const casey = { name: "Casey Placeholder", email: `e2e-casey-${id}@example.com` };
const customer = { first: "Jordan", last: "Sample", name: "Jordan Sample", email: `jordan.sample.${run}@example.com`, phone: fakeNumber() };
const source = `E2E phone desk ${run}`;
const firstTask = "E2E test call back";
const secondTask = "E2E test send the brochure";

const textGate = "Texts cannot be sent from this store right now. DealerDynamo support can help.";
const emailGate = "Email cannot be sent from this store right now. DealerDynamo support can help.";

let dealer: TestDealer | undefined;
let storeId: string;
let senders: { sms: string; email: string };
let leadId: string;
let leadDay: string;
let showedMarked = false;
const contexts: BrowserContext[] = [];
let staff: Page;
let adminPage: Page;
let rileyPage: Page;
let morganPage: Page;
let caseyPage: Page;
const people: Record<string, DealerAdmin> = {};
/** The account `who` set up when they accepted their invitation. */
function accountOf(who: { email: string }) {
  const person = people[who.email];
  if (person === undefined) throw new Error("This person did not accept their invitation.");
  return person.account;
}

const menu = (page: Page) => page.getByRole("navigation", { name: "Main menu" });
const heading = (page: Page, name: string) => page.getByRole("heading", { level: 1, name });
const dialog = (page: Page) => page.getByRole("dialog");
const composer = (page: Page) => page.getByRole("region", { name: "Write to the customer" });

async function newPerson(browser: import("@playwright/test").Browser, who: { name: string; email: string }, landing: string, timezoneId: string): Promise<Page> {
  const context = await browser.newContext({ storageState: { cookies: [], origins: [] }, timezoneId });
  contexts.push(context);
  const page = await context.newPage();
  watchSockets(page);
  people[who.email] = await acceptInvitationAs(page, { ...who, landing: (p) => heading(p, landing) });
  return page;
}

test.beforeAll(async ({ browser }) => {
  const staffContext = await browser.newContext({ storageState: operatorStorageState });
  contexts.push(staffContext);
  staff = await staffContext.newPage();
  dealer = await createTestDealer(staff, "crm daily work");
  storeId = await storeIdOf(staff, dealer);
  senders = await giveStoreSenders(staff, dealer, storeId, run);

  const admin = await dealerAdminSession(browser, dealer);
  contexts.push(admin.context);
  adminPage = admin.page;
  await inviteColleague(adminPage, { ...riley, role: "Salesperson" });
  await inviteColleague(adminPage, { ...morgan, role: "Sales Manager" });
  await inviteColleague(adminPage, { ...casey, role: "Office" });
  rileyPage = await newPerson(browser, riley, "My day", "America/Los_Angeles");
  morganPage = await newPerson(browser, morgan, "My day", "America/New_York");
  caseyPage = await newPerson(browser, casey, "Colleagues", "America/New_York");
});

test.afterAll(async () => {
  if (dealer !== undefined && !staff.isClosed()) await changeTestDealerStatus(staff, dealer, "Close").catch(() => undefined);
  for (const context of contexts.reverse()) await context.close().catch(() => undefined);
});

test("an administrator lands on administration, whose menu leads to the CRM area", async () => {
  // The administrator's start page (they were on People to invite).
  await adminPage.goto("/");
  await expect(adminPage).toHaveURL(/\/admin$/);
  await expect(heading(adminPage, "Overview")).toBeVisible();
  const links = await menu(adminPage).getByRole("link").allTextContents();
  expect(links.indexOf("CRM"), "CRM is in the administration menu").toBeGreaterThanOrEqual(0);
  expect(links.indexOf("CRM"), "CRM comes before Chat").toBeLessThan(links.findIndex((l) => l.startsWith("Chat")));
  await menu(adminPage).getByRole("link", { name: "CRM" }).click();
  await expect(adminPage).toHaveURL(/\/crm$/);
  await expect(heading(adminPage, "My day")).toBeVisible();
  await expect(menu(adminPage).getByRole("link")).toHaveText(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Dashboard", "Chat", "Administration"]);
  // One store: no store selector.
  await expect(adminPage.getByRole("combobox", { name: "Store" })).toHaveCount(0);
  await expect(myDaySection(adminPage, "New leads waiting for you")).toContainText("No new leads waiting.");
  await expectAccessibleAtBothWidths(adminPage, "the administrator's empty My day");
  await adminPage.context().close();
});

test("a salesperson lands on My day, with the store's time zone named and the store kept for the session", async () => {
  await signIn(rileyPage, accountOf(riley));
  await expect(rileyPage).toHaveURL(/\/crm$/);
  await expect(menu(rileyPage).getByRole("link")).toHaveText(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Chat"]);
  // The salesperson's browser is in Pacific time; the store's times are Eastern and say so.
  await expect(rileyPage.getByText("Times are in Eastern Time, the store's time zone.")).toBeVisible();
  const kept = await keptStoreKeys(rileyPage);
  expect(kept, "one kept store").toHaveLength(1);
  const value = await rileyPage.evaluate<string | null, string>((key) => sessionStorage.getItem(key), kept[0] ?? "");
  expect(value?.toLowerCase()).toBe(storeId.toLowerCase());
  await expectAccessibleAtBothWidths(rileyPage, "the salesperson's empty My day");
  // Their live connection is up for the rest of the file's pushes.
  await gotoWithHub(rileyPage, "/crm", hub);
  await expect(heading(rileyPage, "My day")).toBeVisible();
});

test("the manager enters a phone lead by hand: it is theirs, and their own action raises no toast", async () => {
  await signIn(morganPage, accountOf(morgan));
  await expect(morganPage).toHaveURL(/\/crm$/);
  await expect(menu(morganPage).getByRole("link", { name: "Dashboard" })).toBeVisible();
  await gotoWithHub(morganPage, "/crm/leads/new", hub);
  await expect(heading(morganPage, "New lead")).toBeVisible();
  await expectAccessibleAtBothWidths(morganPage, "New lead");

  await morganPage.getByRole("button", { name: "Create the lead" }).click();
  await expect(morganPage.getByText("Enter where the lead came from.")).toBeVisible();
  await expect(morganPage.getByText("Enter an email address or a phone number.")).toBeVisible();
  await expectAccessibleAtBothWidths(morganPage, "New lead with field problems");

  await morganPage.getByLabel(/^Source/).fill(source);
  await morganPage.getByLabel(/^Category/).selectOption("Phone");
  await morganPage.getByLabel(/^Type/).selectOption("Sales");
  await morganPage.getByLabel("First name").fill(customer.first);
  await morganPage.getByLabel("Last name").fill(customer.last);
  await morganPage.getByLabel("Email address").fill(customer.email);
  await morganPage.getByLabel("Phone number").fill(customer.phone);
  // The toast (and its own-action rule) acts on crm.lead.assigned, which the server sends after crm.lead.created, and only on its
  // personal copy (the "assigned" frame; the tenant-wide "notify" copy arrives first and can never raise the toast): wait for that one.
  const ownPush = watchHubPush(morganPage, hub, ["assigned"], "crm.lead.assigned");
  const rileyHeard = watchHubPush(rileyPage, hub, ["notify", "assigned"], "crm.lead.created");
  leadDay = storeClock().day;
  await morganPage.getByRole("button", { name: "Create the lead" }).click();

  await expect(morganPage).toHaveURL(/\/crm\/leads\/[0-9a-f-]{36}$/i);
  leadId = (/\/crm\/leads\/([0-9a-f-]{36})$/i.exec(new URL(morganPage.url()).pathname) ?? [])[1] ?? "";
  await expect(heading(morganPage, customer.name)).toBeVisible();
  await expect(leadFact(morganPage, "Assigned to")).toHaveText(morgan.name);
  await expect(leadFact(morganPage, "First response")).toHaveText("No response yet");
  await ownPush.received();
  await afterRender(morganPage);
  await expect(toast(morganPage, "New lead assigned to you")).toHaveCount(0);
  // A lead that went to someone else is not news for the salesperson either.
  await rileyHeard.received();
  await afterRender(rileyPage);
  await expect(toast(rileyPage, "New lead assigned to you")).toHaveCount(0);
  await expectAccessibleAtBothWidths(morganPage, "the lead page, the manager's own lead");
});

test("the manager assigns the lead to the salesperson, whose open page gets the toast and opens the lead", async () => {
  await morganPage.getByRole("button", { name: /^(Reassign|Assign)$/ }).click();
  await expect(dialog(morganPage)).toHaveAccessibleName("Assign this lead");
  await expectAccessibleAtBothWidths(morganPage, "the assign dialog");
  // The people picker is a native select: typing a name's first letters chooses it.
  const salesperson = dialog(morganPage).getByLabel(/^Salesperson/);
  await salesperson.focus();
  await morganPage.keyboard.type("Ri");
  await expect(salesperson.locator("option:checked")).toHaveText(riley.name);
  // Watched from just before Save (the axe runs above take time), on the salesperson's personal copy, the one the toast acts on.
  const assigned = watchHubPush(rileyPage, hub, ["assigned"], "crm.lead.assigned");
  await dialog(morganPage).getByRole("button", { name: "Save" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, `Lead assigned to ${riley.name}.`)).toBeVisible();
  await expect(leadFact(morganPage, "Assigned to")).toHaveText(riley.name);

  await assigned.received();
  const news = toast(rileyPage, "New lead assigned to you");
  await expect(news).toBeVisible(live);
  // Focus holds the toast open (as hovering does, whatever the window's width) while axe runs at both widths.
  await news.getByRole("link", { name: "Open the lead" }).focus();
  await expectAccessibleAtBothWidths(rileyPage, "the salesperson's page with the new lead toast");
  await expect(news).toBeVisible();
  // Held under the pointer, it stays while it is read.
  await news.hover();
  await news.getByRole("link", { name: "Open the lead" }).click();
  await expect(rileyPage).toHaveURL(new RegExp(`/crm/leads/${leadId}$`, "i"));
  await expect(heading(rileyPage, customer.name)).toBeVisible();
  await expect(leadFact(rileyPage, "Assigned to")).toHaveText(riley.name);
  await expectAccessibleAtBothWidths(rileyPage, "the lead page the toast opened");

  await gotoWithHub(rileyPage, "/crm", hub);
  await expect(myDaySection(rileyPage, "New leads waiting for you").getByRole("listitem").filter({ hasText: customer.name })).toContainText("Waiting");
  await expectAccessibleAtBothWidths(rileyPage, "My day with a new lead waiting");
});

test("a text to a number with no agreement is refused before anything is queued", async () => {
  await rileyPage.goto(`/crm/leads/${leadId}`);
  await expect(heading(rileyPage, customer.name)).toBeVisible();
  await composer(rileyPage).getByRole("radio", { name: "Text" }).check();
  await composer(rileyPage).getByLabel("Message").fill(`E2E test text, not a real conversation (${run})`);
  const answer = rileyPage.waitForResponse((r) => r.request().method() === "POST" && /\/api\/customers\/[^/]+\/messages$/.test(new URL(r.url()).pathname));
  await composer(rileyPage).getByRole("button", { name: "Send text" }).click();
  expect((await answer).status()).toBe(409);
  await expect(composer(rileyPage).getByText("This customer has not agreed to get texts at this number.")).toBeVisible();
  await expect(composer(rileyPage).getByText("If they agreed when you spoke, record their consent, then send again.")).toBeVisible();
  await expect(rileyPage.getByText("Text to the customer", { exact: true })).toHaveCount(0);
  await expectAccessibleAtBothWidths(rileyPage, "the composer's consent refusal");
});

test("after their agreement is recorded a text is queued in the store's hours, or refused for quiet hours outside them", async () => {
  await composer(rileyPage).getByRole("alert").getByRole("button", { name: "Record agreement" }).click();
  await expect(dialog(rileyPage)).toHaveAccessibleName("Record that they agreed to texts");
  await expectAccessibleAtBothWidths(rileyPage, "the agreement dialog");
  await dialog(rileyPage).getByRole("button", { name: "Record their agreement" }).click();
  await expect(dialog(rileyPage)).toBeHidden();
  await expect(composer(rileyPage).getByText(/^Agreed to texts on \d{1,2} [A-Z][a-z]{2} \d{4}/)).toBeVisible();

  const window = textWindow();
  const answer = rileyPage.waitForResponse((r) => r.request().method() === "POST" && /\/api\/customers\/[^/]+\/messages$/.test(new URL(r.url()).pathname));
  await composer(rileyPage).getByRole("button", { name: "Send text" }).click();
  const sent = await answer;
  // The store's clock decides; within 3 minutes of 8:00 AM or 9:00 PM either answer is right.
  if (window === "open") expect(sent.status()).toBe(202);
  else if (window === "closed") expect(sent.status()).toBe(409);
  else expect([202, 409]).toContain(sent.status());

  if (sent.status() === 409) {
    expect(((await sent.json()) as { type?: string }).type ?? "").toMatch(/quiet-hours$/);
    await expect(composer(rileyPage).getByText("Texts cannot be sent to this customer right now.")).toBeVisible();
    await expect(composer(rileyPage).getByText(/^You can send it from \d{1,2} [A-Z][a-z]{2} \d{4}, 8:00 AM \(Eastern Time\)\. Nothing was queued/)).toBeVisible();
    await expect(rileyPage.getByText("Text to the customer", { exact: true })).toHaveCount(0);
    await expectAccessibleAtBothWidths(rileyPage, "the composer's quiet-hours refusal");
  } else {
    await expect(toast(rileyPage, "Message queued to send.")).toBeVisible();
    await expect(rileyPage.getByText("Text to the customer", { exact: true })).toBeVisible(live);
    // The worker took it and the sending gate held it: a test dealer's texting is not live.
    await expect(rileyPage.getByText(textGate)).toBeVisible(afterWorker);
    await expectAccessibleAtBothWidths(rileyPage, "the lead page's History with a text not sent");
  }
});

test("an email is queued, shown in the history, and held by the store's sending gate", async () => {
  await composer(rileyPage).getByRole("radio", { name: "Email" }).check();
  await composer(rileyPage).getByLabel("Subject").fill("E2E test subject");
  await composer(rileyPage).getByLabel("Message").fill(`E2E test email, not a real conversation (${run})`);
  await composer(rileyPage).getByRole("button", { name: "Send email" }).click();
  await expect(toast(rileyPage, "Message queued to send.")).toBeVisible();
  await expect(rileyPage.getByText("Email to the customer", { exact: true })).toBeVisible(live);
  await expect(rileyPage.getByText(emailGate)).toBeVisible(afterWorker);
  await expectAccessibleAtBothWidths(rileyPage, "the lead page's History with an email not sent");
});

test("a reply from the customer raises a toast on the salesperson's open page and waits for their answer", async ({ request }) => {
  await gotoWithHub(rileyPage, "/crm", hub);
  await expect(heading(rileyPage, "My day")).toBeVisible();
  const received = watchHubPush(rileyPage, hub, ["assigned", "notify"], "crm.message.received");
  expect(await sendInboundText(request, { from: customer.phone, to: senders.sms, body: `E2E test reply from the customer, not a real conversation (${run})` })).toBe(202);
  await received.received();
  const replied = toast(rileyPage, "A customer replied");
  await expect(replied).toBeVisible(live);
  await expect(myDaySection(rileyPage, "Customers waiting for your reply")).toContainText(customer.name, afterPush);
  // Focus holds the toast open (as hovering does, whatever the window's width) while axe runs at both widths.
  await replied.getByRole("link", { name: "Open the customer" }).focus();
  await expectAccessibleAtBothWidths(rileyPage, "My day with a customer waiting and the reply toast");
  await expect(replied).toBeVisible();
  await replied.hover();
  await replied.getByRole("link", { name: "Open the customer" }).click();
  await expect(heading(rileyPage, customer.name)).toBeVisible();
  await expect(rileyPage.getByText("Text from the customer", { exact: true })).toBeVisible();
  await expectAccessibleAtBothWidths(rileyPage, "the customer page's History");
});

test("a logged call answers the customer and the lead", async () => {
  await rileyPage.goto(`/crm/leads/${leadId}`);
  await expect(heading(rileyPage, customer.name)).toBeVisible();
  await rileyPage.getByRole("group", { name: "Log what happened" }).getByRole("button", { name: "Log a call" }).click();
  await expect(dialog(rileyPage)).toHaveAccessibleName("Log a call");
  await dialog(rileyPage).getByRole("radio", { name: "You called them" }).check();
  await dialog(rileyPage).getByLabel(/^Outcome/).fill("E2E test: left a voicemail");
  await expectAccessibleAtBothWidths(rileyPage, "the log a call dialog");
  await dialog(rileyPage).getByRole("button", { name: "Log call" }).click();
  await expect(dialog(rileyPage)).toBeHidden();
  await expect(toast(rileyPage, "Call logged.")).toBeVisible();
  await expect(rileyPage.getByText("Call to the customer", { exact: true })).toBeVisible(live);
  await expect(rileyPage.getByText("Outcome: E2E test: left a voicemail")).toBeVisible();
  await expect(leadFact(rileyPage, "First response")).not.toHaveText("No response yet", live);

  await gotoWithHub(rileyPage, "/crm", hub);
  await expect(myDaySection(rileyPage, "Customers waiting for your reply")).toContainText("Nobody is waiting for a reply from you.");
  await expect(myDaySection(rileyPage, "New leads waiting for you")).toContainText("No new leads waiting.");
});

test("tasks added on the lead are on My day, and one is completed from Tasks", async () => {
  await rileyPage.goto(`/crm/leads/${leadId}`);
  await rileyPage.getByRole("tab", { name: "Tasks and appointments" }).click();
  const tasks = rileyPage.getByRole("region", { name: "Tasks" });
  for (const title of [firstTask, secondTask]) {
    await tasks.getByRole("button", { name: "Add task" }).click();
    await expect(dialog(rileyPage)).toHaveAccessibleName("Add a task");
    await dialog(rileyPage).getByLabel(/^Title/).fill(title);
    await dialog(rileyPage).getByLabel(/^Due day/).fill(storeClock().day);
    await dialog(rileyPage).getByLabel(/^Due time/).fill("23:55");
    if (title === firstTask) await expectAccessibleAtBothWidths(rileyPage, "the add task dialog");
    await dialog(rileyPage).getByRole("button", { name: "Add task" }).click();
    await expect(dialog(rileyPage)).toBeHidden();
    await expect(tasks.getByRole("heading", { level: 3, name: title })).toBeVisible(live);
  }

  await rileyPage.goto("/crm");
  const due = myDaySection(rileyPage, "Your tasks due today or overdue");
  await expect(due).toContainText(firstTask);
  await expect(due).toContainText(secondTask);
  await expectAccessibleAtBothWidths(rileyPage, "My day with tasks due");
  await menu(rileyPage).getByRole("link", { name: "Tasks" }).click();
  await expect(heading(rileyPage, "Tasks")).toBeVisible();
  const row = rileyPage.getByRole("listitem").filter({ has: rileyPage.getByRole("heading", { level: 3, name: firstTask }) });
  await row.getByRole("button", { name: "Complete" }).click();
  await expect(dialog(rileyPage)).toHaveAccessibleName("Complete this task");
  await dialog(rileyPage).getByLabel(/^Outcome/).fill("E2E test: done");
  await expectAccessibleAtBothWidths(rileyPage, "the complete task dialog");
  await dialog(rileyPage).getByRole("button", { name: "Complete" }).click();
  await expect(dialog(rileyPage)).toBeHidden();
  await expect(rileyPage.getByRole("heading", { level: 3, name: firstTask })).toHaveCount(0);
  await expectAccessibleAtBothWidths(rileyPage, "Tasks");

  await menu(rileyPage).getByRole("link", { name: "My day" }).click();
  await expect(myDaySection(rileyPage, "Your tasks due today or overdue")).not.toContainText(firstTask, live);
  await expect(myDaySection(rileyPage, "Your tasks due today or overdue")).toContainText(secondTask);
});

test("an appointment is booked after a customer search, confirmed and marked as showed", async () => {
  const slot = appointmentSlot();
  test.info().annotations.push({ type: "slot", description: slot.today ? "today" : "tomorrow: the store's day ends within 30 minutes, Showed is not marked" });
  await menu(rileyPage).getByRole("link", { name: "Appointments" }).click();
  await expect(heading(rileyPage, "Appointments")).toBeVisible();
  await expect(rileyPage.getByRole("radio", { name: "Mine" })).toBeChecked();
  await rileyPage.getByRole("button", { name: "Book appointment" }).click();
  await expect(dialog(rileyPage)).toHaveAccessibleName("Book an appointment: choose the customer");
  await dialog(rileyPage).getByRole("searchbox", { name: /^Find the customer/ }).fill(customer.email);
  await dialog(rileyPage).getByRole("button", { name: "Search" }).click();
  await dialog(rileyPage).getByRole("button", { name: new RegExp(customer.name) }).click();
  await expect(dialog(rileyPage)).toHaveAccessibleName("Book an appointment");
  await dialog(rileyPage).getByLabel(/^Day/).fill(slot.day);
  await dialog(rileyPage).getByLabel(/^Start time/).fill(slot.time);
  await dialog(rileyPage).getByLabel("Length").selectOption({ label: "15 minutes" });
  await expectAccessibleAtBothWidths(rileyPage, "the book appointment dialog");
  await dialog(rileyPage).getByRole("button", { name: "Book appointment" }).click();
  await expect(dialog(rileyPage)).toBeHidden();
  await expect(toast(rileyPage, "Appointment booked.")).toBeVisible();

  // Booking does not move the page's day; for a slot tomorrow type its day (clicking Next day could go one too far across midnight).
  if (!slot.today) await rileyPage.getByRole("group", { name: "Choose the day" }).getByLabel(/^Day/).fill(slot.day);
  const list = rileyPage.getByRole("list", { name: `Appointments on ${shortDay(slot.day)}` });
  const row = list.getByRole("listitem").filter({ hasText: customer.name });
  await expect(row).toBeVisible(live);
  await row.getByRole("button", { name: "Confirm" }).click();
  await expect(toast(rileyPage, "Appointment confirmed.")).toBeVisible();
  await expect(row.getByRole("heading", { level: 3 })).toBeFocused();
  await expect(row).toContainText("Confirmed");

  await rileyPage.getByRole("button", { name: "Next day" }).click();
  await expect(list).toHaveCount(0);
  await rileyPage.getByRole("button", { name: "Previous day" }).click();
  await expect(row).toBeVisible();
  await expectAccessibleAtBothWidths(rileyPage, "Appointments with a confirmed appointment");

  if (slot.today) {
    await row.getByRole("button", { name: "Showed" }).click();
    await expect(dialog(rileyPage)).toHaveAccessibleName("Mark as showed?");
    await expectAccessibleAtBothWidths(rileyPage, "the mark as showed dialog");
    await dialog(rileyPage).getByRole("button", { name: "Mark as showed" }).click();
    await expect(toast(rileyPage, "Marked as showed.")).toBeVisible();
    await expect(row).toContainText("Showed");
    showedMarked = true;
    await rileyPage.goto("/crm");
    await expect(myDaySection(rileyPage, "Your appointments today")).toContainText(customer.name);
    await expectAccessibleAtBothWidths(rileyPage, "My day with an appointment today");
  }
});

test("Customers finds the customer by email without putting it in the address, and Leads lists the answered lead", async () => {
  await menu(rileyPage).getByRole("link", { name: "Customers" }).click();
  await expect(heading(rileyPage, "Customers")).toBeVisible();
  await rileyPage.getByRole("searchbox", { name: /^Find a customer/ }).fill(customer.email);
  await rileyPage.getByRole("search", { name: "Find a customer" }).getByRole("button", { name: "Search" }).click();
  await expect(rileyPage.getByText("1 customer matches.")).toBeVisible();
  await expect(rileyPage.getByRole("link", { name: customer.name })).toBeVisible();
  expect(rileyPage.url()).not.toContain(customer.email);
  expect(rileyPage.url().toLowerCase()).not.toContain("jordan");
  await expectAccessibleAtBothWidths(rileyPage, "Customers with one match");

  await menu(rileyPage).getByRole("link", { name: "Leads" }).click();
  await expect(heading(rileyPage, "Leads")).toBeVisible();
  const row = rileyPage.getByRole("row").filter({ hasText: customer.name });
  await expect(row).toBeVisible();
  await expect(row).not.toContainText("Not answered yet");
  await expectAccessibleAtBothWidths(rileyPage, "Leads");
});

test("the manager reads the salesperson's tasks, takes the lead back and closes it with its opportunity", async () => {
  await menu(morganPage).getByRole("link", { name: "Leads" }).click();
  await expect(heading(morganPage, "Leads")).toBeVisible();
  await expect(morganPage.getByRole("row").filter({ hasText: customer.name })).toContainText(riley.name);
  await expectAccessibleAtBothWidths(morganPage, "the manager's Leads");

  await menu(morganPage).getByRole("link", { name: "Tasks" }).click();
  await expect(heading(morganPage, "Tasks")).toBeVisible();
  await morganPage.getByLabel("Whose tasks").selectOption({ label: riley.name });
  await morganPage.getByRole("button", { name: "Show tasks" }).click();
  await expect(morganPage.getByText(`${riley.name}'s tasks at ${dealer?.storeName ?? ""}, and their tasks linked only to a customer.`)).toBeVisible();
  const row = morganPage.getByRole("listitem").filter({ has: morganPage.getByRole("heading", { level: 3, name: secondTask }) });
  await expect(row).toBeVisible();
  await expectAccessibleAtBothWidths(morganPage, "the manager's Tasks with the salesperson's tasks");
  await row.getByRole("button", { name: "Reassign" }).click();
  await expect(dialog(morganPage)).toHaveAccessibleName("Reassign task");
  await expectAccessibleAtBothWidths(morganPage, "the reassign task dialog");
  await dialog(morganPage).getByRole("button", { name: "Cancel" }).click();
  await expect(dialog(morganPage)).toBeHidden();

  await morganPage.goto(`/crm/leads/${leadId}`);
  await expect(heading(morganPage, customer.name)).toBeVisible();
  await morganPage.getByRole("button", { name: "Reassign" }).click();
  const salesperson = dialog(morganPage).getByLabel(/^Salesperson/);
  await salesperson.selectOption({ label: `${morgan.name} (you)` });
  await dialog(morganPage).getByRole("button", { name: "Save" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(leadFact(morganPage, "Assigned to")).toHaveText(morgan.name);

  await morganPage.getByRole("button", { name: "Close this lead" }).click();
  await expect(dialog(morganPage)).toHaveAccessibleName("Close this lead");
  await dialog(morganPage).getByRole("radio", { name: /^Mark as lost/ }).check();
  await dialog(morganPage).getByLabel(/^Reason/).fill("E2E test: bought elsewhere");
  await expectAccessibleAtBothWidths(morganPage, "the close lead dialog");
  await dialog(morganPage).getByRole("button", { name: "Close the lead" }).click();
  await expect(dialog(morganPage)).toBeHidden();
  await expect(toast(morganPage, "Lead marked lost.")).toBeVisible();
  const leadRegion = morganPage.getByRole("region", { name: "Lead" });
  await expect(leadRegion).toContainText("Lost");
  await expect(leadRegion).toContainText("E2E test: bought elsewhere");
  await expect(morganPage.getByText("The lead is closed, but its opportunity is still open.")).toHaveCount(0);
  await expectAccessibleAtBothWidths(morganPage, "a closed lead");
});

test("the manager's dashboard counts the store's days; a salesperson has none, even by address", async () => {
  await menu(morganPage).getByRole("link", { name: "Dashboard" }).click();
  await expect(heading(morganPage, "Dashboard")).toBeVisible();
  const days = morganPage.getByRole("form", { name: "Days to show" });
  const today = storeClock().day;
  await days.getByLabel(/^From/).fill(leadDay);
  await days.getByLabel(/^To/).fill(today);
  await days.getByRole("button", { name: "Show" }).click();
  const range = leadDay === today ? shortDay(today) : `${shortDay(leadDay)} to ${shortDay(today)}`;
  await expect(morganPage.getByTestId("dashboard-status")).toContainText(`Showing ${range}. Figures as of`);
  await expect(dashboardFigure(morganPage, "Leads").locator("dd").first()).toHaveText("1");
  await expect(dashboardFigure(morganPage, "Appointments set").locator("dd").first()).toHaveText("1");
  if (showedMarked) await expect(dashboardFigure(morganPage, "Showed").locator("dd").first()).toHaveText("1");
  await expect(dashboardFigure(morganPage, "Lost").locator("dd").first()).toHaveText("1");
  // Leads 1 and Sold 0 for the run's own source (its name is the row header, so a "1" in it cannot pass this).
  await expect(morganPage.getByRole("table", { name: /^Leads by source at / }).getByRole("row").filter({ hasText: source }).getByRole("cell")).toHaveText(["1", "0"]);
  const byPerson = morganPage.getByRole("table", { name: /^Figures by person at / });
  await expect(byPerson.getByRole("row").filter({ hasText: riley.name })).toBeVisible();
  await expect(byPerson.getByRole("row").filter({ hasText: morgan.name })).toBeVisible();
  await expectAccessibleAtBothWidths(morganPage, "the dashboard");
  await morganPage.getByRole("group", { name: "Quick choices" }).getByRole("button", { name: "Last 7 days" }).click();
  // The last 7 days end with the store's today (read again: the run may have passed midnight).
  await expect(morganPage.getByTestId("dashboard-status")).toContainText(`Showing ${shortDay(dayPlus(storeClock().day, -6))} to `);

  const dashboardReads: string[] = [];
  rileyPage.on("request", (r) => {
    if (new URL(r.url()).pathname === "/api/crm/dashboard") dashboardReads.push(r.url());
  });
  await rileyPage.goto("/crm/dashboard");
  await expect(heading(rileyPage, "Page not found")).toBeVisible();
  await expect(menu(rileyPage).getByRole("link", { name: "Dashboard" })).toHaveCount(0);
  expect(dashboardReads, "no dashboard read for a salesperson").toEqual([]);
  await expectAccessibleAtBothWidths(rileyPage, "Page not found in the CRM area");
});

test("an office person lands on chat and sees only Customers in the CRM area", async () => {
  await signIn(caseyPage, accountOf(casey));
  await expect(caseyPage).toHaveURL(/\/chat$/);
  await expectAccessibleAtBothWidths(caseyPage, "chat, where an office person lands");
  await menu(caseyPage).getByRole("link", { name: "CRM" }).click();
  await expect(caseyPage).toHaveURL(/\/crm\/customers$/);
  await expect(heading(caseyPage, "Customers")).toBeVisible();
  await expect(menu(caseyPage).getByRole("link")).toHaveText(["Customers", "Chat"]);
  await caseyPage.getByRole("searchbox", { name: /^Find a customer/ }).fill(customer.email);
  await caseyPage.getByRole("search", { name: "Find a customer" }).getByRole("button", { name: "Search" }).click();
  await expect(caseyPage.getByRole("link", { name: customer.name })).toBeVisible();
  await expectAccessibleAtBothWidths(caseyPage, "Customers for an office person");
  await caseyPage.goto("/crm/dashboard");
  await expect(heading(caseyPage, "Page not found")).toBeVisible();
  await expectAccessibleAtBothWidths(caseyPage, "Page not found for an office person");
});

test("signing out forgets the kept store", async () => {
  await rileyPage.goto("/crm");
  await expect(heading(rileyPage, "My day")).toBeVisible();
  expect(await keptStoreKeys(rileyPage)).toHaveLength(1);
  await rileyPage.getByRole("button", { name: "Sign out" }).click();
  await expect(heading(rileyPage, "Sign in")).toBeVisible();
  expect(await keptStoreKeys(rileyPage)).toEqual([]);
});
