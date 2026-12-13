import { randomBytes } from "node:crypto";
import { expect, type Browser, type BrowserContext, type Locator, type Page } from "@playwright/test";
import type { TestDealer } from "./dealers";
import { invitationToken } from "./mail";
import { signIn, type SignInAccount } from "./signIn";
import { memoryStepStore } from "./totp";

/**
 * A test account of a dealership: its first administrator, or a person they invited. The account lives only as long as this run: its
 * password is made up here and its authenticator key is read from the setup page; both are kept in memory only, never written to disk
 * (unlike the development operator's key).
 */
export interface DealerAdmin {
  account: SignInAccount;
  name: string;
}

/** A password the account rules accept (12 or more characters, every kind), different on every run. */
export function newPassword(): string {
  return `E2e-${randomBytes(9).toString("base64url")}-Aa1!`;
}

/** Someone invited to a dealership: their address and name, and the heading they see once fully signed in. */
export interface Invitee {
  email: string;
  name: string;
  landing: (page: Page) => Locator;
}

/**
 * Opens the invitation page with `token` on `page` (not signed in) and sets `password`. The token is a credential, and the HTML report
 * (kept under CI) records each call's title: `page.goto` puts its whole address there ("Navigate to ...?token=..."), and a boxed
 * `test.step` still lists the calls inside it. So the page is opened without the token, and the token is added by the page itself: an
 * evaluate step is reported as "Evaluate", without its argument. Ends once "Set password" was pressed; the caller checks the outcome.
 */
export async function submitInvitation(page: Page, token: string, password: string): Promise<void> {
  await page.goto("/account/accept-invite");
  await page.evaluate((search: string) => {
    // Runs in the page (this project's types have no DOM).
    (globalThis as unknown as { location: { search: string } }).location.search = search;
  }, `?token=${encodeURIComponent(token)}`);
  await expect(page.getByRole("heading", { level: 1, name: "Set your password" })).toBeVisible();
  await page.getByLabel(/^New password/).fill(password);
  await page.getByLabel("Type the new password again").fill(password);
  await page.getByRole("button", { name: "Set password" }).click();
}

/**
 * Accepts an invitation for `invitee` on `page`, which must not be signed in, and sets a password. The token is the latest invitation
 * to the invitee's address in the development mail folder, unless `token` is given. Ends on "Your account is ready".
 */
export async function acceptInvitationAs(page: Page, invitee: Invitee, token?: string): Promise<DealerAdmin> {
  const used = token ?? (await invitationToken(invitee.email));
  const password = newPassword();
  await submitInvitation(page, used, password);
  await expect(page.getByRole("heading", { level: 1, name: "Your account is ready" })).toBeVisible();

  let key: string | undefined;
  return {
    name: invitee.name,
    account: {
      email: invitee.email,
      password,
      key: () => key,
      saveKey: (value) => {
        key = value;
      },
      steps: memoryStepStore(),
      landing: invitee.landing,
      missingKeyHelp: "This test account already has an authenticator app, but this run did not set it up.",
    },
  };
}

/**
 * Accepts the dealer's invitation (read from the development mail folder) on `page`, which must not be signed in, and sets a password.
 * Ends on "Your account is ready".
 */
export async function acceptInvitation(page: Page, dealer: TestDealer): Promise<DealerAdmin> {
  return acceptInvitationAs(page, {
    email: dealer.adminEmail,
    name: dealer.adminName,
    landing: (p) => p.getByRole("heading", { level: 1, name: "Overview" }),
  });
}

/** Signs the administrator in on `page` (setting up the authenticator the first time) and ends on `/admin`. */
export async function signInAsDealerAdmin(page: Page, admin: DealerAdmin): Promise<void> {
  await signIn(page, admin.account);
  await expect(page).toHaveURL(/\/admin$/);
}

/**
 * A fresh browser context with nobody signed in (the operator's cookies are per context), for the dealer's administrator beside the
 * operator in the same test.
 */
export async function signedOutContext(browser: Browser): Promise<BrowserContext> {
  return browser.newContext({ storageState: { cookies: [], origins: [] } });
}

/** Creates the administrator's account from the invitation and signs them in, in a new context. The caller closes the context. */
export async function dealerAdminSession(browser: Browser, dealer: TestDealer): Promise<{ context: BrowserContext; page: Page; admin: DealerAdmin }> {
  const context = await signedOutContext(browser);
  const page = await context.newPage();
  const admin = await acceptInvitation(page, dealer);
  await signInAsDealerAdmin(page, admin);
  return { context, page, admin };
}
