import { expect, test, type BrowserContext, type Locator, type Page } from "@playwright/test";
import { expectNoAxeViolations } from "./support/axe";
import { acceptInvitation, acceptInvitationAs, signInAsDealerAdmin, signedOutContext, type DealerAdmin } from "./support/dealerAdmin";
import { deactivateByRawSetup, rawSetupAvailable } from "./support/database";
import { changeTestDealerStatus, createTestDealer, uniqueId, type TestDealer } from "./support/dealers";
import { invitationToken, invitationTokens, securityNotices } from "./support/mail";
import { operatorEmail, operatorStorageState } from "./support/operator";
import { recoveryCodesShown, signIn, type SignInAccount } from "./support/signIn";
import { freshCode } from "./support/totp";

// Account recovery plan Task 5: appointing an administrator and resetting two-factor, end to end on the local stack. One test dealer for
// the file; the tests run in order and build on each other.
// (a) The dealer's only administrator joined and was then deactivated by raw set-up (People itself always keeps one Active administrator),
//     so nobody can open People. Staff invite a new administrator with a reason; the invitation arrives; they accept and open People;
//     History shows the invitation as "DealerDynamo staff", without the reason or the staff member.
// (b) The new administrator invites a colleague as Salesperson; staff make that Active colleague an administrator; the notice email
//     arrives; after a reload the colleague's menu has Administration.
// (c) The administrator resets the colleague's two-factor: the colleague's open page is signed out by itself; signing in with their
//     password takes them straight to setting up an authenticator, with no code step and a setup key that differs from the old one;
//     they get recovery codes none of which they were shown before; the notice email arrives; History says who reset it.
// (d) Staff reset the administrator's own two-factor with a reason: the notice arrives, their session ends, they set up a new
//     authenticator, and History shows "DealerDynamo staff".
// Nothing here uses "view as". The test dealer is closed in afterAll.
//
// SIGN-INS: none for the operator (the setup project's stored sign-in); the first administrator once (refused), the new administrator
// twice, the colleague twice; each is its own account, well inside 10 per 15 minutes. INVITATION EMAILS: 1 of the dealership's 20 an hour
// (the colleague; the staff invitation is not counted). TWO-FACTOR RESETS: 2 of the dealership's 10 an hour.
//
// SECRETS: invitation tokens, passwords, authenticator keys, codes and recovery codes stay in memory. No test title, assertion message or
// log line here holds one: comparisons are made in code and only their yes/no answer is asserted.

// A sign-in may wait up to 30 seconds for a fresh authenticator code, and a reset ends a session only at the next stamp check.
test.describe.configure({ mode: "serial", timeout: 240_000 });
// No trace: a failure would keep the invitation tokens, passwords, keys and codes in test-results/.
test.use({ trace: "off" });

/**
 * From a reset: the server checks a session's security stamp at most a minute after it was last checked, and an open chat page reads who
 * is signed in once a minute; plus slack.
 */
const signedOutWithin = 150_000;

const id = uniqueId();
const newAdmin = { name: "Morgan Example", email: `e2e-new-admin-${id}@example.com` };
const colleague = { name: "Riley Example", email: `e2e-colleague-${id}@example.com` };
const inviteReason = `End-to-end test: the dealer's only administrator is gone, inviting a new one (${id})`;
const makeReason = `End-to-end test: the dealer asked for a second administrator (${id})`;
const resetReason = `End-to-end test: the administrator lost their phone and recovery codes (${id})`;

let dealer: TestDealer;
let morgan: DealerAdmin;
let riley: DealerAdmin;
let rileyId: string;
let staffContext: BrowserContext | undefined;
let morganContext: BrowserContext | undefined;
let rileyContext: BrowserContext | undefined;
const others: BrowserContext[] = [];
let staff: Page;
let morganPage: Page;
let rileyPage: Page;
/** The recovery codes each person was last shown, by address (in memory only). */
const codesShown = new Map<string, string[]>();
/** The test dealer while it is still open. */
let toRetire: TestDealer | undefined;

test.beforeAll(async ({ browser }) => {
  // Docker and the local SQL Server container first: without them scenario (a) cannot run, so fail before a dealer is created.
  rawSetupAvailable();
  staffContext = await browser.newContext({ storageState: operatorStorageState });
  staff = await staffContext.newPage();
  dealer = await createTestDealer(staff, "account recovery");
  toRetire = dealer;
});

test.afterAll(async () => {
  for (const context of others) await context.close();
  await rileyContext?.close();
  await morganContext?.close();
  // Closed, best effort, with the staff page still signed in (never a new sign-in).
  if (toRetire !== undefined && staffContext !== undefined && !staff.isClosed()) {
    await changeTestDealerStatus(staff, toRetire, "Close").catch(() => undefined);
  }
  await staffContext?.close();
});

/** The staff dealer page's "People and access" section, read afresh. */
async function peopleAndAccess(): Promise<Locator> {
  await staff.goto(dealer.path);
  await expect(staff.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  const section = staff.getByRole("region", { name: "People and access" });
  await expect(section.getByRole("table")).toBeVisible();
  return section;
}

/** The row of `name` in the section's table of everyone. */
function personRow(section: Locator, name: string): Locator {
  return section
    .getByRole("table")
    .getByRole("row")
    .filter({ has: staff.getByRole("rowheader", { name, exact: true }) });
}

/** The element that has focus holds `text`. */
async function expectFocusOn(page: Page, text: string): Promise<void> {
  await expect(page.locator(":focus")).toContainText(text);
}

/** Opens People from its address (a fresh read). */
async function openPeople(page: Page): Promise<void> {
  await page.goto("/admin/people");
  await expect(page.getByRole("heading", { level: 1, name: "People" })).toBeVisible();
  await expect(page.getByText("Loading people")).toHaveCount(0);
}

/** Opens History and checks it holds every one of `sentences`, and neither the staff reason nor the operator's address. */
async function expectHistory(page: Page, sentences: string[], reasons: string[]): Promise<void> {
  await page.goto("/admin/history");
  await expect(page.getByRole("heading", { level: 1, name: "History" })).toBeVisible();
  for (const sentence of sentences) await expect(page.getByText(sentence, { exact: true })).toBeVisible();
  const main = page.locator("main");
  for (const reason of reasons) await expect(main, "History never shows a staff reason").not.toContainText(reason);
  await expect(main, "History never names the staff member").not.toContainText(operatorEmail());
}

/** The People list's group section headed `heading` (for example "Active (2)"). */
function group(page: Page, heading: string): Locator {
  return page.getByRole("region", { name: heading });
}

/** Keeps the recovery codes `account` is shown when it sets up an authenticator. */
function keepingCodes(account: SignInAccount): SignInAccount {
  return {
    ...account,
    keepRecoveryCodes: (codes) => {
      codesShown.set(account.email, codes);
    },
  };
}

/**
 * After a two-factor reset: `account` signs in with only its password and is taken straight to setting up an authenticator (there is no
 * code step). The new setup key differs from the old one. A code from the new key is accepted and ten recovery codes are shown, none of
 * them one of the codes shown before.
 * Ends on the account's start page. Nothing secret reaches an assertion message.
 */
async function signInAfterReset(page: Page, account: SignInAccount): Promise<void> {
  const oldKey = account.key();
  const oldCodes = codesShown.get(account.email);
  if (oldKey === undefined || oldCodes === undefined) throw new Error("The account's first authenticator was not set up in this run.");

  await page.goto("/sign-in");
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await page.getByLabel("Email address").fill(account.email);
  await page.getByLabel("Password").fill(account.password);
  await page.getByRole("button", { name: "Sign in" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Set up your authenticator app" })).toBeVisible();
  await expect(page.getByRole("heading", { level: 1, name: "Enter your sign-in code" })).toHaveCount(0);

  const link = await page.getByText(/^otpauth:\/\//).textContent();
  const newKey = link === null ? null : new URL(link).searchParams.get("secret");
  if (newKey === null || newKey === "") throw new Error("The enrolment page showed no setup key.");
  expect(newKey === oldKey, "the new setup key differs from the old one").toBe(false);

  const code = page.getByRole("textbox", { name: /^Code/ });
  account.saveKey(newKey);
  await code.fill(await freshCode(newKey, account.steps));
  await page.getByRole("button", { name: "Check code" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Save your recovery codes" })).toBeVisible();
  const newCodes = await recoveryCodesShown(page);
  expect(newCodes.length, "new recovery codes shown").toBe(10);
  expect(newCodes.filter((c) => oldCodes.includes(c)).length, "new recovery codes that were among the old ones").toBe(0);
  codesShown.set(account.email, newCodes);
  await page.getByLabel("I have saved these").check();
  await page.getByRole("button", { name: "Continue" }).click();
  await expect(account.landing(page)).toBeVisible();
}

// (a) The dealer's only administrator accepted their invitation, then was deactivated by raw set-up: they cannot sign in, so nobody can
// open People. Staff see them Deactivated and invite a new administrator with a reason; the invitation arrives; the new administrator
// joins and opens People; History shows "DealerDynamo staff invited ... as an administrator." and never the reason or the staff member.
test("staff invite a new administrator for a dealer whose only administrator is gone, who joins and opens People", async ({ browser }) => {
  const formerContext = await signedOutContext(browser);
  others.push(formerContext);
  const formerPage = await formerContext.newPage();
  const former = await acceptInvitation(formerPage, dealer);
  deactivateByRawSetup(dealer.id, dealer.adminUserId);

  // The only administrator cannot get in (with or without an authenticator set up first, the end is the same refusal).
  await formerPage.goto("/sign-in");
  await formerPage.getByLabel("Email address").fill(former.account.email);
  await formerPage.getByLabel("Password").fill(former.account.password);
  await formerPage.getByRole("button", { name: "Sign in" }).click();
  await expect(formerPage.getByText("This account cannot use DealerDynamo right now.")).toBeVisible();
  await expect(formerPage.getByRole("navigation", { name: "Main menu" })).toHaveCount(0);

  let section = await peopleAndAccess();
  const formerRow = personRow(section, dealer.adminName);
  await expect(formerRow).toContainText("Deactivated");
  await expect(formerRow.getByRole("cell").nth(0)).toHaveText("Deactivated");
  await expect(formerRow.getByRole("cell").nth(1)).toHaveText("Yes");
  // Nobody is Active: there is no one to make an administrator, and no administrator to act.
  await expect(section.getByRole("button", { name: /^Make administrator, / })).toHaveCount(0);
  await expect(section.getByRole("table").getByRole("cell", { name: "Active", exact: true })).toHaveCount(0);

  await section.getByRole("button", { name: "Invite an administrator" }).click();
  const dialog = staff.getByRole("dialog", { name: "Invite an administrator" });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("textbox", { name: /^Name/ }).fill(newAdmin.name);
  await dialog.getByRole("textbox", { name: /^Email address/ }).fill(newAdmin.email);
  await dialog.getByRole("textbox", { name: /^Reason/ }).fill(inviteReason);
  await expectNoAxeViolations(staff, "the staff Invite an administrator dialog");
  await dialog.getByRole("button", { name: "Send invitation" }).click();
  await expect(dialog).toBeHidden();
  await expectFocusOn(staff, `${newAdmin.name} is invited as an administrator. We emailed them a link to join, which works for 7 days.`);
  await expect(section).toContainText(`${newAdmin.name} has not accepted the invitation yet.`);

  // Exactly one invitation, the staff one.
  const invitations = await invitationTokens(newAdmin.email, 1);
  // No assertion here may print a token or a link on failure: only counts, paths and yes/no answers.
  expect(invitations.length, "invitations to the new administrator").toBe(1);
  const [invitation] = invitations;
  if (invitation === undefined) throw new Error("One invitation was expected.");
  expect(invitation.path).toBe("/account/accept-invite");

  morganContext = await signedOutContext(browser);
  morganPage = await morganContext.newPage();
  morgan = await acceptInvitationAs(
    morganPage,
    { ...newAdmin, landing: (p) => p.getByRole("heading", { level: 1, name: "Overview" }) },
    invitation.token,
  );
  morgan.account = keepingCodes(morgan.account);
  await signInAsDealerAdmin(morganPage, morgan);

  await openPeople(morganPage);
  await expect(group(morganPage, "Active (1)")).toContainText(newAdmin.name);
  await expect(group(morganPage, "Deactivated (1)")).toContainText(dealer.adminName);
  await expectHistory(morganPage, [`DealerDynamo staff invited ${newAdmin.name} as an administrator.`], [inviteReason]);

  section = await peopleAndAccess();
  await expect(personRow(section, newAdmin.name).getByRole("cell").nth(0)).toHaveText("Active");
  await expect(section.getByText(`${newAdmin.name} has not accepted the invitation yet.`)).toHaveCount(0);
});

// (b) The new administrator invites a colleague as Salesperson, who joins and lands on My day (the CRM area) without Administration. Staff
// make them an administrator with a reason; the MadeAdministrator notice arrives; after a reload their menu has Administration.
test("staff make an Active colleague an administrator, who sees Administration after a reload", async ({ browser }) => {
  await morganPage.goto("/admin/people/invite");
  await expect(morganPage.getByRole("heading", { level: 1, name: "Invite a person" })).toBeVisible();
  await morganPage.getByRole("textbox", { name: /^Name/ }).fill(colleague.name);
  await morganPage.getByRole("textbox", { name: /^Email address/ }).fill(colleague.email);
  await morganPage.getByRole("checkbox", { name: /^Salesperson/ }).check();
  await morganPage.getByRole("button", { name: "Send invitation" }).click();
  await expect(morganPage).toHaveURL(/\/admin\/people$/);
  await morganPage.getByRole("link", { name: colleague.name }).click();
  await expect(morganPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  rileyId = (/\/admin\/people\/([0-9a-f-]{36})$/i.exec(new URL(morganPage.url()).pathname) ?? [])[1] ?? "";
  expect(rileyId, "the person's id in the page's address").not.toBe("");

  rileyContext = await signedOutContext(browser);
  rileyPage = await rileyContext.newPage();
  riley = await acceptInvitationAs(
    rileyPage,
    {
      ...colleague,
      landing: (p) => p.getByRole("heading", { level: 1, name: "My day" }),
    },
    await invitationToken(colleague.email),
  );
  riley.account = keepingCodes(riley.account);
  await signIn(rileyPage, riley.account);
  await expect(rileyPage).toHaveURL(/\/crm$/);
  const rileyMenu = rileyPage.getByRole("navigation", { name: "Main menu" });
  await expect(rileyMenu.getByRole("link")).toHaveText(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Chat"]);

  const section = await peopleAndAccess();
  const row = personRow(section, colleague.name);
  await expect(row.getByRole("cell").nth(1)).toHaveText("No");
  await row.getByRole("button", { name: `Make administrator, ${colleague.name}` }).click();
  const dialog = staff.getByRole("dialog", { name: `Make ${colleague.name} an administrator?` });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("textbox", { name: /^Reason/ }).fill(makeReason);
  await dialog.getByRole("button", { name: "Make administrator" }).click();
  await expect(dialog).toBeHidden();
  await expectFocusOn(
    staff,
    `${colleague.name} is now an administrator at every store. We emailed them to say so. Changes to what they can do apply within a minute.`,
  );
  await expect(personRow(section, colleague.name).getByRole("cell").nth(1)).toHaveText("Yes");
  expect(await securityNotices(colleague.email, 1), "the notices to the colleague").toEqual([
    { notice: "MadeAdministrator", hasLink: false },
  ]);

  await rileyPage.reload();
  await expect(rileyPage.getByRole("heading", { level: 1, name: "My day" })).toBeVisible();
  // An administrator holds every permission at every store: the Dashboard too, and Administration.
  await expect(rileyMenu.getByRole("link")).toHaveText(["My day", "Leads", "Customers", "Tasks", "Appointments", "Showroom", "Dashboard", "Chat", "Administration"]);
  await rileyMenu.getByRole("link", { name: "Administration" }).click();
  await expect(rileyPage.getByRole("heading", { level: 1, name: "Overview" })).toBeVisible();

  await expectHistory(morganPage, [`DealerDynamo staff made ${colleague.name} an administrator.`], [makeReason]);
});

// (c) The administrator resets the colleague's two-factor from the colleague's page. The colleague's open chat page ends on the sign-in
// page by itself; their password then leads straight to setting up an authenticator (no code step, a different setup key); they get
// recovery codes none of which they had before. The TwoFactorReset notice arrives, and History names the administrator.
test("an administrator resets a colleague's two-factor; the colleague is signed out and sets up a new authenticator", async () => {
  await rileyPage.goto("/chat");
  await expect(rileyPage.getByRole("heading", { level: 1, name: "Colleagues" })).toBeVisible();

  await morganPage.goto(`/admin/people/${rileyId}`);
  await expect(morganPage.getByRole("heading", { level: 1, name: colleague.name })).toBeVisible();
  await morganPage.getByRole("button", { name: "Reset two-factor" }).click();
  const dialog = morganPage.getByRole("dialog", { name: `Reset ${colleague.name}'s two-factor?` });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("button", { name: "Reset two-factor" }).click();
  const resetAt = Date.now();
  await expect(dialog).toBeHidden();
  await expect(morganPage.getByText(`${colleague.name}'s two-factor is reset. They will be signed out within a minute.`)).toBeVisible();
  expect(await securityNotices(colleague.email, 1), "the notices to the colleague").toEqual([{ notice: "TwoFactorReset", hasLink: false }]);

  // The colleague's page, untouched since the reset, ends on the sign-in page by itself.
  await expect(rileyPage.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible({
    timeout: Math.max(1_000, signedOutWithin - (Date.now() - resetAt)),
  });
  await expect(rileyPage.getByText("Your session has ended. Sign in again to carry on where you were.")).toBeVisible();

  // Now an administrator, they start on their administration area.
  await signInAfterReset(rileyPage, { ...riley.account, landing: (p) => p.getByRole("heading", { level: 1, name: "Overview" }) });
  await expect(rileyPage).toHaveURL(/\/admin$/);

  await expectHistory(morganPage, [`${newAdmin.name} reset ${colleague.name}'s two-factor.`], []);
});

// (d) Staff reset the administrator's own two-factor (an administrator cannot reset their own) with a reason. The notice arrives, their
// session ends, they set up a new authenticator with new recovery codes, and History shows "DealerDynamo staff", not the reason.
test("staff reset the administrator's own two-factor with a reason", async () => {
  // The administrator's own page offers no reset of their own two-factor.
  await openPeople(morganPage);
  await morganPage.getByRole("link", { name: newAdmin.name }).click();
  await expect(morganPage.getByRole("heading", { level: 1, name: newAdmin.name })).toBeVisible();
  await expect(morganPage.getByRole("button", { name: "Reset two-factor" })).toHaveCount(0);

  const section = await peopleAndAccess();
  await personRow(section, newAdmin.name)
    .getByRole("button", { name: `Reset two-factor, ${newAdmin.name}` })
    .click();
  const dialog = staff.getByRole("dialog", { name: `Reset ${newAdmin.name}'s two-factor?` });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("textbox", { name: /^Reason/ }).fill(resetReason);
  await expectNoAxeViolations(staff, "the staff Reset two-factor dialog");
  await dialog.getByRole("button", { name: "Reset two-factor" }).click();
  const resetAt = Date.now();
  await expect(dialog).toBeHidden();
  await expectFocusOn(staff, `${newAdmin.name}'s two-factor is reset. They will be signed out within a minute.`);
  expect(await securityNotices(newAdmin.email, 1), "the notices to the administrator").toEqual([
    { notice: "TwoFactorReset", hasLink: false },
  ]);

  // Their session ends: a reload of an administration page leads to the sign-in page once the server has checked the session again.
  await expect(async () => {
    await morganPage.goto("/admin");
    await expect(morganPage.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible({ timeout: 5_000 });
  }).toPass({ timeout: Math.max(1_000, signedOutWithin - (Date.now() - resetAt)), intervals: [5_000] });

  await signInAfterReset(morganPage, morgan.account);
  await expect(morganPage).toHaveURL(/\/admin$/);
  await expectHistory(
    morganPage,
    [
      `DealerDynamo staff reset ${newAdmin.name}'s two-factor.`,
      `${newAdmin.name} reset ${colleague.name}'s two-factor.`,
      `DealerDynamo staff made ${colleague.name} an administrator.`,
      `DealerDynamo staff invited ${newAdmin.name} as an administrator.`,
    ],
    [inviteReason, makeReason, resetReason],
  );
});
