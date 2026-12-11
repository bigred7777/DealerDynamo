import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Page } from "@playwright/test";
import { signIn } from "./signIn";
import type { StepStore } from "./totp";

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

/** The operator's last used time step, in the git-ignored file (the operator signs in again on every run of the suite). */
const fileSteps: StepStore = {
  last: () => (existsSync(lastStepFile) ? Number(readFileSync(lastStepFile, "utf8")) : 0),
  save: (step) => {
    mkdirSync(authFolder, { recursive: true });
    writeFileSync(lastStepFile, String(step), "utf8");
  },
};

/**
 * Signs in on `page` as the development operator and ends on the dealer list. Enrols the authenticator first if the account has none
 * yet (the key shown on the page is kept in the git-ignored key file), and answers the two-factor step otherwise.
 */
export async function signInAsOperator(page: Page): Promise<void> {
  await signIn(page, {
    email: operatorEmail(),
    password: operatorPassword(),
    key: storedKey,
    saveKey,
    steps: fileSteps,
    landing: (p) => p.getByRole("heading", { level: 1, name: "Dealers" }),
    missingKeyHelp:
      "The development operator already has an authenticator app, and this machine has no key for it. Set " +
      "DP_E2E_OPERATOR_TOTP_SECRET to the setup key that was shown when the authenticator was set up.",
  });
}
