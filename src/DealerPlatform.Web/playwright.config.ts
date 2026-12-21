import { defineConfig, devices } from "@playwright/test";
import { localTarget } from "./config/e2eTarget";

// End-to-end tests (e2e/) run in Chromium against a running stack: the AppHost (`aspire run` from the repository root), never mocks.
// Environment (nothing secret is committed; see e2e/support/operator.ts and the root README, "Run it locally"):
// - DP_E2E_BASE_URL: the `web` address the Aspire dashboard (or `aspire describe`) shows, for example https://localhost:44325.
//   Defaults to https://localhost:5173, the dev server's address when it runs on its own (`npm run dev`).
// - DP_E2E_OPERATOR_PASSWORD (required), DP_E2E_OPERATOR_EMAIL, DP_E2E_OPERATOR_TOTP_SECRET: the development operator.
// - DP_E2E_PRODUCTION_URL: for `npm run e2e:build` only, the API's own address serving the production build (`npm run build` first),
//   for example https://localhost:52133. That project signs in at this address itself, so it does not need DP_E2E_BASE_URL.
// - DP_E2E_ALLOW_REMOTE=1: run against an address that is not this machine. Without it, both addresses must be localhost, 127.0.0.1
//   or ::1 (config/e2eTarget.ts), because the suite creates test dealers that cannot be deleted.
//   e2e/account-recovery.spec.ts stops at once under it: its raw set-up reaches only this machine's SQL Server container.
// - DP_E2E_MAIL_FOLDER: where the API writes account emails in development (default playwright/.mail, the folder the AppHost sets);
//   the dealer administration specs read invitations there (e2e/support/mail.ts). Never a real mailbox.
// - DP_E2E_SQL_CONTAINER: the AppHost's SQL Server container, for the one raw database set-up (e2e/support/database.ts), when it is not
//   found by itself.
// - DP_E2E_WEBHOOK_SIGNING_KEY: the local stack's webhook signing key, which the AppHost generates on its first run
//   (`aspire secret get Parameters:webhook-signing-key` from the repository root). e2e/crm-daily-work.spec.ts signs a made-up inbound text
//   with it; that test stops with the reason when it is not set.
// - DP_E2E_CHROMIUM_PATH: a Chrome or Chromium to use instead of Playwright's own (`npx playwright install chromium`), on a machine
//   where that download is not possible.
const executablePath = process.env["DP_E2E_CHROMIUM_PATH"];
const chromium = {
  ...devices["Desktop Chrome"],
  // The narrowest width the console is laid out for.
  viewport: { width: 1280, height: 900 },
  ...(executablePath === undefined || executablePath === "" ? {} : { launchOptions: { executablePath } }),
};
const storageState = "playwright/.auth/operator.json";
const productionStorageState = "playwright/.auth/operator-production.json";
const productionURL = localTarget(process.env["DP_E2E_PRODUCTION_URL"] ?? "https://localhost:52133", "DP_E2E_PRODUCTION_URL", process.env);
const baseURL = localTarget(process.env["DP_E2E_BASE_URL"] ?? "https://localhost:5173", "DP_E2E_BASE_URL", process.env);

export default defineConfig({
  testDir: "./e2e",
  outputDir: "./test-results",
  // One real stack and one operator account: the specs run one at a time (each sign-in needs its own authenticator code).
  workers: 1,
  fullyParallel: false,
  forbidOnly: !!process.env["CI"],
  retries: 0,
  reporter: process.env["CI"] ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL,
    // The dev server's and the API's development certificates are self-signed.
    ignoreHTTPSErrors: true,
    // A trace records what was typed and shown, the operator's password and the authenticator set-up link included. Under CI the HTML
    // report would embed it (and reports get uploaded), so no trace is kept there.
    trace: process.env["CI"] ? "off" : "retain-on-failure",
  },
  projects: [
    { name: "setup", testMatch: /auth\.setup\.ts$/, use: chromium },
    // The same sign-in at the production address (under the API's Content-Security-Policy), for the production project.
    { name: "setup-production", testMatch: /auth\.setup\.ts$/, use: { ...chromium, baseURL: productionURL } },
    {
      name: "chromium",
      testIgnore: /production-build\.spec\.ts$/,
      dependencies: ["setup"],
      use: { ...chromium, storageState },
    },
    {
      // The production build served by the API under its Content-Security-Policy (`npm run e2e:build`).
      name: "production",
      testMatch: /production-build\.spec\.ts$/,
      dependencies: ["setup-production"],
      use: { ...chromium, storageState: productionStorageState, baseURL: productionURL },
    },
  ],
});
