import { defineConfig, devices } from "@playwright/test";

// End-to-end tests live in e2e/ and run against a running app (the AppHost, or the API serving a build). Browsers are installed separately:
// `npx playwright install`. DP_E2E_BASE_URL overrides the default dev server address.
export default defineConfig({
  testDir: "./e2e",
  outputDir: "./test-results",
  forbidOnly: !!process.env["CI"],
  retries: process.env["CI"] ? 2 : 0,
  reporter: process.env["CI"] ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: process.env["DP_E2E_BASE_URL"] ?? "https://localhost:5173",
    ignoreHTTPSErrors: true,
    trace: "on-first-retry",
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
});
