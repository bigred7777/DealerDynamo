import { expect, type Locator, type Page } from "@playwright/test";
import { freshCode, type StepStore } from "./totp";

/** One account's sign-in: its address and password, and where its authenticator key and last used step are kept. */
export interface SignInAccount {
  email: string;
  password: string;
  /** The authenticator key, once known (undefined before the account has set one up). */
  key(): string | undefined;
  /** Keeps the key read from the setup page when the account sets up its authenticator. */
  saveKey(key: string): void;
  steps: StepStore;
  /** What the person sees once fully signed in (their start page's heading). */
  landing(page: Page): Locator;
  /** Said when the account already has an authenticator and no key is known. */
  missingKeyHelp: string;
}

/**
 * Signs `account` in on `page` and ends on its start page. Sets up the authenticator first if the account has none yet (the key is read
 * from the setup link on the page, which carries it exactly), and answers the two-factor step otherwise.
 */
export async function signIn(page: Page, account: SignInAccount): Promise<void> {
  await page.goto("/sign-in");
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await page.getByLabel("Email address").fill(account.email);
  await page.getByLabel("Password").fill(account.password);
  await page.getByRole("button", { name: "Sign in" }).click();

  const enrol = page.getByRole("heading", { level: 1, name: "Set up your authenticator app" });
  const twoFactor = page.getByRole("heading", { level: 1, name: "Enter your sign-in code" });
  const landing = account.landing(page);
  await expect(enrol.or(twoFactor).or(landing)).toBeVisible();

  if (await enrol.isVisible()) {
    const link = await page.getByText(/^otpauth:\/\//).textContent();
    const key = link === null ? null : new URL(link).searchParams.get("secret");
    if (key === null || key === "") throw new Error("The enrolment page showed no setup key.");
    account.saveKey(key);
    await page.getByRole("textbox", { name: /^Code/ }).fill(await freshCode(key, account.steps));
    await page.getByRole("button", { name: "Check code" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Save your recovery codes" })).toBeVisible();
    await page.getByLabel("I have saved these").check();
    await page.getByRole("button", { name: "Continue" }).click();
  } else if (await twoFactor.isVisible()) {
    const key = account.key();
    if (key === undefined) throw new Error(account.missingKeyHelp);
    await page.getByRole("textbox", { name: /^Code/ }).fill(await freshCode(key, account.steps));
    await page.getByRole("button", { name: "Continue" }).click();
  }

  await expect(landing).toBeVisible();
}
