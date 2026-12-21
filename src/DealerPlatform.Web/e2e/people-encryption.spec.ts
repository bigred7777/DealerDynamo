import { expect, test, type BrowserContext, type Page } from "@playwright/test";
import { gotoWithHub, messageWith, runId, watchChatPush, watchSockets } from "./support/chat";
import { rawSetupAvailable, searchDealershipForText, type SearchResult } from "./support/database";
import { acceptInvitationAs, dealerAdminSession, signedOutContext, type DealerAdmin } from "./support/dealerAdmin";
import { changeTestDealerStatus, createTestDealer, uniqueId, type TestDealer } from "./support/dealers";
import { invitationTokens } from "./support/mail";
import { operatorStorageState } from "./support/operator";
import { signIn } from "./support/signIn";

// People data encryption Task 9: after real use of the product, the database holds no person's name or address in plain form. One test
// dealer for the file; the tests run in order and build on each other. Its first administrator joins; they invite a colleague whose
// address is typed in mixed case with a "+" tag and whose name has an accented letter and an apostrophe (the application's JSON writer
// escapes all three, so a search must decode JSON to be worth anything); the same address in another case is refused as in use; the
// colleague accepts the invitation from the development mail folder and signs in; People, chat in both directions, History and the staff
// console's "People and access" show the names (and never "Name unavailable"); the colleague is renamed (the one write that re-encrypts an
// existing person) and a third person is invited and sent the invitation again (final review C M6); then the whole database is searched,
// read only, for every person's names (old and new) and addresses in several spellings: nothing is found, while the dealer's store name,
// which only the dealership's change log and its store row hold, is found in the change log's column (so a search that skipped the change
// log cannot pass; final review C M5). The search proves within itself that it reads escaped and nested JSON and bytes
// (e2e/support/database.ts). Nothing here prints a value other than this file's own made-up ones. The test dealer is closed in afterAll.
//
// SIGN-INS: none for the operator (the setup project's stored sign-in); the administrator once; the colleague once. Each is its own
// account, well inside 10 per 15 minutes. INVITATION EMAILS: 3 of the dealership's 20 an hour (the colleague's; the third person's and its
// send again; the address-in-use attempt sends and counts nothing; the create-dealer invitation is staff's and not counted). CHAT SENDS: 1
// by each person.
//
// SECRETS: invitation tokens, passwords and authenticator keys stay in memory; no title or assertion message holds one.

// A sign-in may wait up to 30 seconds for a fresh authenticator code; the search reads every text column of the database.
test.describe.configure({ mode: "serial", timeout: 240_000 });
// No trace: a failure would keep the invitation tokens and the throwaway passwords in test-results/.
test.use({ trace: "off" });

const live = { timeout: 15_000 };
const id = uniqueId();
const run = runId();
const colleague = { name: `Zoë O'Quinn E2E ${id}`, email: `Zoe.Quinn+E2E-${id}@example.com` };
const renamed = `Zoë O'Quinn-Ramírez E2E ${id}`;
const third = { name: `Rowan Thirdperson E2E ${id}`, email: `Rowan.Third+E2E-${id}@example.com` };
const toColleague = `E2E test message to a colleague, not a real conversation (${run})`;
const fromColleague = `E2E test reply from a colleague, not a real conversation (${run})`;

let dealer: TestDealer;
let admin: DealerAdmin;
let zoe: DealerAdmin;
let zoeId: string;
let staffContext: BrowserContext | undefined;
let adminContext: BrowserContext | undefined;
let zoeContext: BrowserContext | undefined;
let staff: Page;
let adminPage: Page;
let zoePage: Page;
let toRetire: TestDealer | undefined;

test.beforeAll(async ({ browser }) => {
  // Docker and the local SQL Server container first: without them the search cannot run, so fail before a dealer is created.
  rawSetupAvailable();
  staffContext = await browser.newContext({ storageState: operatorStorageState });
  staff = await staffContext.newPage();
  dealer = await createTestDealer(staff, "people encryption");
  toRetire = dealer;
});

test.afterAll(async () => {
  await zoeContext?.close();
  await adminContext?.close();
  // Closed, best effort, with the staff page still signed in (never a new sign-in).
  if (toRetire !== undefined && staffContext !== undefined && !staff.isClosed()) {
    await changeTestDealerStatus(staff, toRetire, "Close").catch(() => undefined);
  }
  await staffContext?.close();
});

/** No name on the page is the placeholder for a name that could not be decrypted. */
async function expectNoUnavailableName(page: Page): Promise<void> {
  await expect(page.getByText("Name unavailable")).toHaveCount(0);
}

/** Every spelling of a person's address and name a plain copy could be stored in. */
function spellings(person: { email: string; name: string }): string[] {
  const local = person.email.split("@")[0] ?? "";
  const escaped = (text: string) =>
    Array.from(text)
      .map((ch) => (/^[A-Za-z0-9 .@-]$/.test(ch) ? ch : `\\u${ch.charCodeAt(0).toString(16).padStart(4, "0").toUpperCase()}`))
      .join("");
  return [
    person.email,
    person.email.toLowerCase(),
    person.email.toUpperCase(),
    local,
    local.split("+")[0] ?? local,
    escaped(person.email),
    encodeURIComponent(person.email),
    person.name,
    person.name.toUpperCase(),
    person.name.normalize("NFD"),
    escaped(person.name),
  ].filter((text, index, all) => text.length >= 6 && all.indexOf(text) === index);
}

/** The columns a search found, for an assertion message: names and counts only. */
function where(result: SearchResult): string {
  return Object.entries(result.byColumn)
    .map(([column, count]) => `${column}: ${String(count)}`)
    .join("; ");
}

test("the first administrator joins and invites a colleague with a mixed-case address", async ({ browser }) => {
  ({ context: adminContext, page: adminPage, admin } = await dealerAdminSession(browser, dealer));
  watchSockets(adminPage);

  await adminPage.goto("/admin/people/invite");
  await expect(adminPage.getByRole("heading", { level: 1, name: "Invite a person" })).toBeVisible();
  await adminPage.getByRole("textbox", { name: /^Name/ }).fill(colleague.name);
  await adminPage.getByRole("textbox", { name: /^Email address/ }).fill(colleague.email);
  await adminPage.getByRole("checkbox", { name: /^Salesperson/ }).check();
  await adminPage.getByRole("button", { name: "Send invitation" }).click();

  await expect(adminPage).toHaveURL(/\/admin\/people$/);
  await expect(adminPage.getByText(`${colleague.name} is invited. We emailed them a link to join, which works for 7 days.`)).toBeVisible();
  // The address reads back exactly as typed: the encrypted value keeps its letter case.
  await expect(adminPage.getByRole("region", { name: "Invited (1)" })).toContainText(colleague.email);
  await expectNoUnavailableName(adminPage);
});

test("the same address in another case is refused as in use, and nothing is sent", async () => {
  await adminPage.goto("/admin/people/invite");
  await adminPage.getByRole("textbox", { name: /^Name/ }).fill(`${colleague.name} Again`);
  await adminPage.getByRole("textbox", { name: /^Email address/ }).fill(`  ${colleague.email.toLowerCase()}  `);
  await adminPage.getByRole("checkbox", { name: /^Salesperson/ }).check();
  await adminPage.getByRole("button", { name: "Send invitation" }).click();

  await expect(adminPage.getByText("Someone at your dealership already has this address.", { exact: true })).toBeVisible();
  await expect(adminPage.getByText("Nothing was sent.")).toBeVisible();
  await adminPage.getByRole("link", { name: `Open ${colleague.name}'s page` }).click();
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  zoeId = (/\/admin\/people\/([0-9a-f-]{36})$/i.exec(new URL(adminPage.url()).pathname) ?? [])[1] ?? "";
  expect(zoeId, "the person's id in the page's address").not.toBe("");
});

test("the colleague accepts the emailed invitation and signs in", async ({ browser }) => {
  // Exactly one: the refused attempt sent nothing. The mail folder compares addresses without regard to case.
  const invitations = await invitationTokens(colleague.email, 1);
  // No assertion here may print a token or a link on failure: only counts and paths.
  expect(invitations.length, "invitations to the colleague").toBe(1);
  const [invitation] = invitations;
  if (invitation === undefined) throw new Error("One invitation was expected.");

  zoeContext = await signedOutContext(browser);
  zoePage = await zoeContext.newPage();
  watchSockets(zoePage);
  zoe = await acceptInvitationAs(
    zoePage,
    { ...colleague, landing: (p) => p.getByRole("heading", { level: 1, name: "My day" }) },
    invitation.token,
  );
  await signIn(zoePage, zoe.account);
  // A salesperson lands on the CRM area's My day (CRM daily work).
  await expect(zoePage).toHaveURL(/\/crm$/);
});

test("People shows the colleague's name and the address as typed", async () => {
  await adminPage.goto("/admin/people");
  await expect(adminPage.getByText("Loading people")).toHaveCount(0);
  await expect(adminPage.getByRole("region", { name: "Active (2)" })).toContainText(colleague.name);
  await expect(adminPage.getByRole("region", { name: "Active (2)" })).toContainText(admin.name);
  await expectNoUnavailableName(adminPage);

  await adminPage.goto(`/admin/people/${zoeId}`);
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await adminPage.getByRole("button", { name: "Edit", exact: true }).click();
  await expect(adminPage.getByText(`Email address: ${colleague.email}. It cannot be changed.`)).toBeVisible();
  await expectNoUnavailableName(adminPage);
});

test("chat in both directions shows each person's name", async () => {
  await gotoWithHub(zoePage, "/chat", "/hubs/notifications");
  await gotoWithHub(adminPage, "/chat", "/hubs/notifications");
  const row = adminPage.getByRole("list", { name: "Your colleagues" }).getByRole("link").filter({ hasText: colleague.name });
  await expect(row).toBeVisible();
  await row.click();
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();

  const toZoe = watchChatPush(zoePage, "/hubs/notifications", "message");
  await adminPage.getByRole("textbox", { name: "Message" }).fill(toColleague);
  await adminPage.getByRole("textbox", { name: "Message" }).press("Enter");
  await expect(messageWith(adminPage, toColleague)).toContainText("You");
  await toZoe.received();

  await zoePage.getByRole("list", { name: "Your colleagues" }).getByRole("link").filter({ hasText: admin.name }).click();
  await expect(zoePage.getByRole("heading", { level: 1, name: admin.name })).toBeVisible();
  await expect(messageWith(zoePage, toColleague)).toContainText(admin.name);
  const toAdmin = watchChatPush(adminPage, "/hubs/notifications", "message");
  await zoePage.getByRole("textbox", { name: "Message" }).fill(fromColleague);
  await zoePage.getByRole("textbox", { name: "Message" }).press("Enter");
  await toAdmin.received();
  await expect(messageWith(adminPage, fromColleague)).toContainText(colleague.name, live);
  await expectNoUnavailableName(adminPage);
  await expectNoUnavailableName(zoePage);
});

test("History and the staff console's People and access show the names", async () => {
  await adminPage.goto("/admin/history");
  await expect(adminPage.getByRole("heading", { level: 1, name: "History" })).toBeVisible();
  await expect(
    adminPage.getByText(`${admin.name} invited ${colleague.name} as Salesperson at ${dealer.storeName}.`, { exact: true }),
  ).toBeVisible();
  await expectNoUnavailableName(adminPage);

  await staff.goto(dealer.path);
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  const table = staff.getByRole("region", { name: "People and access" }).getByRole("table");
  await expect(table).toContainText(colleague.name);
  await expect(table).toContainText(dealer.adminName);
  await expectNoUnavailableName(staff);
});

test("the colleague is renamed, and a third person is invited and sent the invitation again", async () => {
  await adminPage.goto(`/admin/people/${zoeId}`);
  await expect(adminPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await adminPage.getByRole("button", { name: "Edit", exact: true }).click();
  await adminPage.getByRole("textbox", { name: /^Name/ }).fill(renamed);
  await adminPage.getByRole("button", { name: "Save changes" }).click();
  await expect(adminPage.getByRole("heading", { level: 1, name: renamed })).toBeVisible();
  await expectNoUnavailableName(adminPage);

  await adminPage.goto("/admin/people/invite");
  await adminPage.getByRole("textbox", { name: /^Name/ }).fill(third.name);
  await adminPage.getByRole("textbox", { name: /^Email address/ }).fill(third.email);
  await adminPage.getByRole("checkbox", { name: /^Salesperson/ }).check();
  await adminPage.getByRole("button", { name: "Send invitation" }).click();
  await expect(adminPage).toHaveURL(/\/admin\/people$/);
  await adminPage.getByRole("region", { name: "Invited (1)" }).getByRole("link").filter({ hasText: third.name }).click();
  await expect(adminPage.getByRole("heading", { level: 1, name: third.name })).toBeVisible();
  await adminPage.getByRole("button", { name: "Send again" }).click();
  await expect(adminPage.getByText(`The invitation was sent to ${third.name} again. The earlier link no longer works.`)).toBeVisible();
  expect((await invitationTokens(third.email, 2)).length, "invitations to the third person").toBe(2);
  await expectNoUnavailableName(adminPage);
});

test("the database holds no person's name nor address in any spelling, and the search reads the change log", () => {
  // Two searches, each up to 240 s in sqlcmd plus 30 s for docker (e2e/support/database.ts): room for both.
  test.setTimeout(600_000);
  // The control: the store name, a made-up value of this run that the dealership's change log holds in JSON (the dealer's creation row).
  // Its hit in the change log's column proves the change log's rows were read (the store row alone would not).
  const control = searchDealershipForText(dealer.id, [dealer.storeName]);
  expect(control.byColumn["platform.AuditLog.AfterJson"] ?? 0, `the store name is found in the change log (${where(control)})`).toBeGreaterThanOrEqual(1);

  const texts = [
    ...spellings(colleague),
    ...spellings({ email: colleague.email, name: renamed }),
    ...spellings(third),
    ...spellings({ email: dealer.adminEmail, name: dealer.adminName }),
  ].filter((text, index, all) => all.indexOf(text) === index);
  const found = searchDealershipForText(dealer.id, texts);
  expect(found.total, `values holding a person's name or address in plain form (${where(found)})`).toBe(0);
});
