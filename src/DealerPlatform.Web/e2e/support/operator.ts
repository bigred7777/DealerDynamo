import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, type Page } from "@playwright/test";
import { codeForStep, msUntilStep, stepAt } from "./totp";

/**
 * The development operator the AppHost creates on its first run (README, "Run it locally"). Nothing secret is written here: the
 * password and the authenticator key come from environment variables, or (the key only) from a git-ignored file this suite writes
 * on the machine where it enrolled the operator's authenticator.
 *
 * - DP_E2E_OPERATOR_EMAIL: defaults to the development operator, operator@example.com.
 * - DP_E2E_OPERATOR_PASSWORD: required. Read it with `aspire secret get Parameters:operator-password` from the repository root.
 * - DP_E2E_OPERATOR_TOTP_SECRET: the operator's authenticator setup key. Needed only once the operator has an authenticator and this
 *   machine has no key file: then either give the key, or sign in once by hand and use the same key here.
 */

const authFolder = join(dirname(fileURLToPath(import.meta.url)), "..", "..", "playwright", ".auth");

/** The signed-in operator's cookies, written by the setup project and used by every spec that starts signed in. */
export const operatorStorageState = join(authFolder, "operator.json");

/** The same, signed in at the production address (the `setup-production` project, for `npm run e2e:build`). */
export const productionStorageState = join(authFolder, "operator-production.json");

/** The authenticator key this suite enrolled with, on this machine only (git-ignored, like the Aspire secrets file). */
const keyFile = join(authFolder, "operator-authenticator-key.txt");

/** The last time step a code was sent for: the server accepts each code once, so the next sign-in waits for a new step. */
const lastStepFile = join(authFolder, "operator-last-step.txt");

export function operatorEmail(): string {
  return process.env["DP_E2E_OPERATOR_EMAIL"] ?? "operator@example.com";
}

function operatorPassword(): string {
  const password = process.env["DP_E2E_OPERATOR_PASSWORD"];
  if (password === undefined || password === "") {
    throw new Error(
      "Set DP_E2E_OPERATOR_PASSWORD to the development operator's password. From the repository root: " +
        "aspire secret get Parameters:operator-password",
    );
  }
  return password;
}

function storedKey(): string | undefined {
  const fromEnvironment = process.env["DP_E2E_OPERATOR_TOTP_SECRET"];
  if (fromEnvironment !== undefined && fromEnvironment !== "") return fromEnvironment;
  return existsSync(keyFile) ? readFileSync(keyFile, "utf8").trim() : undefined;
}

function saveKey(key: string): void {
  mkdirSync(authFolder, { recursive: true });
  writeFileSync(keyFile, key, { encoding: "utf8", mode: 0o600 });
}

/**
 * A code from a time step no earlier sign-in of this suite used. Waiting for the clock (at most one 30-second step) is the
 * authenticator's own rule, not a wait for the page: the server refuses a code it has already accepted.
 */
async function freshCode(key: string): Promise<string> {
  const last = existsSync(lastStepFile) ? Number(readFileSync(lastStepFile, "utf8")) : 0;
  const step = Math.max(stepAt(Date.now()), last + 1);
  const wait = msUntilStep(step, Date.now());
  if (wait > 0) {
    await new Promise((resolve) => {
      setTimeout(resolve, wait + 250);
    });
  }
  mkdirSync(authFolder, { recursive: true });
  writeFileSync(lastStepFile, String(step), "utf8");
  return codeForStep(key, step);
}

/**
 * Signs in on `page` as the development operator and ends on the dealer list. Enrols the authenticator first if the account has none
 * yet (the key shown on the page is kept in the git-ignored key file), and answers the two-factor step otherwise.
 */
export async function signInAsOperator(page: Page): Promise<void> {
  await page.goto("/sign-in");
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await page.getByLabel("Email address").fill(operatorEmail());
  await page.getByLabel("Password").fill(operatorPassword());
  await page.getByRole("button", { name: "Sign in" }).click();

  const enrol = page.getByRole("heading", { level: 1, name: "Set up your authenticator app" });
  const twoFactor = page.getByRole("heading", { level: 1, name: "Enter your sign-in code" });
  const dealers = page.getByRole("heading", { level: 1, name: "Dealers" });
  await expect(enrol.or(twoFactor).or(dealers)).toBeVisible();

  if (await enrol.isVisible()) {
    // The setup link carries the key exactly (the grouped key on the page has spaces for reading aloud).
    const link = await page.getByText(/^otpauth:\/\//).textContent();
    const key = link === null ? null : new URL(link).searchParams.get("secret");
    if (key === null || key === "") throw new Error("The enrolment page showed no setup key.");
    saveKey(key);
    await page.getByRole("textbox", { name: /^Code/ }).fill(await freshCode(key));
    await page.getByRole("button", { name: "Check code" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Save your recovery codes" })).toBeVisible();
    await page.getByLabel("I have saved these").check();
    await page.getByRole("button", { name: "Continue" }).click();
  } else if (await twoFactor.isVisible()) {
    const key = storedKey();
    if (key === undefined) {
      throw new Error(
        "The development operator already has an authenticator app, and this machine has no key for it. Set " +
          "DP_E2E_OPERATOR_TOTP_SECRET to the setup key that was shown when the authenticator was set up.",
      );
    }
    await page.getByRole("textbox", { name: /^Code/ }).fill(await freshCode(key));
    await page.getByRole("button", { name: "Continue" }).click();
  }

  await expect(dealers).toBeVisible();
}
