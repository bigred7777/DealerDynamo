import { expect, test, type Page } from "@playwright/test";

// The production build served by the API (`npm run build`, then the API with that wwwroot) under its Content-Security-Policy: the app
// loads with no console error and no CSP violation, signed out and signed in, including a dialog and the staff hub's WebSocket (loaded
// from the lazily loaded SignalR chunk). Run with `npm run e2e:build`.

// No trace: a failure would keep the operator's session cookie and what was typed in test-results/.
test.use({ trace: "off" });

interface Problems {
  messages: string[];
}

/**
 * Collects console errors and CSP violations on `page`. The one expected console line is the browser's own note that a request
 * answered 401: the app asks the API who is signed in, and a signed-out visitor gets 401 for that by design.
 */
async function watch(page: Page): Promise<Problems> {
  const problems: Problems = { messages: [] };
  // Added by the browser itself, before the app's own scripts: the policy does not apply to it.
  await page.addInitScript({
    content:
      'document.addEventListener("securitypolicyviolation", (e) => console.error("CSP violation: " + e.violatedDirective + ' +
      '" blocked " + (e.blockedURI || "inline content")));',
  });
  page.on("console", (message) => {
    if (message.type() !== "error") return;
    const text = message.text();
    const path = new URL(message.location().url || "about:blank").pathname;
    const expected401 = text.includes("status of 401") && /^\/(api|ops)\//.test(path);
    if (!expected401) problems.messages.push(`${text} (${message.location().url})`);
  });
  page.on("pageerror", (error) => problems.messages.push(`Uncaught: ${error.message}`));
  return problems;
}

test.describe("signed out", () => {
  test.use({ storageState: { cookies: [], origins: [] } });

  test("the sign-in page loads under the CSP with no console error", async ({ page }) => {
    const problems = await watch(page);
    const response = await page.goto("/sign-in");
    expect(response?.headers()["content-security-policy"]).toContain("style-src 'self'");
    await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
    await expect(page.getByLabel("Email address")).toBeVisible();
    expect(problems.messages).toEqual([]);
  });
});

test("the dealer list, a dealer and its status dialog load under the CSP with no console error", async ({ page }) => {
  const problems = await watch(page);
  // The staff connection (chat plan): the SignalR client is the build's first lazily loaded chunk. Its WebSocket must open under the
  // policy (connect-src 'self') and the hub must answer the handshake (an empty JSON object, then the record separator).
  const staffHub = page.waitForEvent("websocket", { predicate: (socket) => new URL(socket.url()).pathname === "/hubs/staff", timeout: 15_000 });
  await page.goto("/dealers");
  const socket = await staffHub;
  await socket.waitForEvent("framereceived", {
    predicate: (frame) => (typeof frame.payload === "string" ? frame.payload : frame.payload.toString("utf8")).startsWith("{}"),
    timeout: 15_000,
  });
  expect(socket.isClosed()).toBe(false);
  await expect(page.getByRole("heading", { level: 1, name: "Dealers" })).toBeVisible();
  await page.getByRole("table", { name: "Dealers" }).getByRole("link", { name: "Demo Auto Group" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Demo Auto Group" })).toBeVisible();

  for (const tab of ["Texting", "Email", "Contract limits", "Settings"]) {
    await page.getByRole("navigation", { name: "Dealer sections" }).getByRole("link", { name: tab }).click();
    await expect(page.getByRole("heading", { level: 2, name: tab })).toBeVisible();
  }

  await page.getByRole("button", { name: "Change status" }).click();
  await page.getByRole("group", { name: "Change status" }).getByRole("button", { name: "Suspend" }).click();
  const dialog = page.getByRole("dialog", { name: "Suspend dealer" });
  await expect(dialog).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();

  expect(problems.messages).toEqual([]);
});
