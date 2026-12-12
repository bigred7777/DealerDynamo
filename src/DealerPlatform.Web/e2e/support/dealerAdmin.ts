import { randomBytes } from "node:crypto";
import { expect, type Browser, type BrowserContext, type Page } from "@playwright/test";
import type { TestDealer } from "./dealers";
import { invitationToken } from "./mail";
import { signIn, type SignInAccount } from "./signIn";
import { memoryStepStore } from "./totp";

/**
 * A test dealer's first administrator. The account lives only as long as this run: its password is made up here and its authenticator
 * key is read from the setup page; both are kept in memory only, never written to disk (unlike the development operator's key).
 */
export interface DealerAdmin {
  account: SignInAccount;
  name: string;
}

/** A password the account rules accept (12 or more characters, every kind), different on every run. */
function newPassword(): string {
  return `E2e-${randomBytes(9).toString("base64url")}-Aa1!`;
}

/**
 * Accepts the dealer's invitation (read from the development mail folder) on `page`, which must not be signed in, and sets a password.
 * Ends on "Your account is ready".
 */
export async function acceptInvitation(page: Page, dealer: TestDealer): Promise<DealerAdmin> {
  const token = await invitationToken(dealer.adminEmail);
  const password = newPassword();
  // The token is a credential, and the HTML report (kept under CI) records each call's title: `page.goto` puts its whole address there
  // ("Navigate to ...?token=..."), and a boxed `test.step` still lists the calls inside it. So the page is opened without the token,
  // and the token is added by the page itself: an evaluate step is reported as "Evaluate", without its argument.
  await page.goto("/account/accept-invite");
  await page.evaluate((search: string) => {
    // Runs in the page (this project's types have no DOM).
    (globalThis as unknown as { location: { search: string } }).location.search = search;
  }, `?token=${encodeURIComponent(token)}`);
  await expect(page.getByRole("heading", { level: 1, name: "Set your password" })).toBeVisible();
  await page.getByLabel(/^New password/).fill(password);
  await page.getByLabel("Type the new password again").fill(password);
  await page.getByRole("button", { name: "Set password" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Your account is ready" })).toBeVisible();

  let key: string | undefined;
  return {
    name: dealer.adminName,
    account: {
      email: dealer.adminEmail,
      password,
      key: () => key,
      saveKey: (value) => {
        key = value;
      },
      steps: memoryStepStore(),
      landing: (p) => p.getByRole("heading", { level: 1, name: "Overview" }),
      missingKeyHelp: "This test administrator already has an authenticator app, but this run did not set it up.",
    },
  };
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
