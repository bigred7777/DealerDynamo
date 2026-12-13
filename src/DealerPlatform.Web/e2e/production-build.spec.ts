import { expect, test, type BrowserContext, type Page } from "@playwright/test";
import { escapeRegExp, expectSameWindow, gotoWithHub, markWindow, messageWith, runId, watchChatPush, watchSockets } from "./support/chat";
import { acceptInvitation, signInAsDealerAdmin, signedOutContext, type DealerAdmin } from "./support/dealerAdmin";
import { changeTestDealerStatus, createTestDealer, type TestDealer } from "./support/dealers";
import { operatorEmail, productionStorageState } from "./support/operator";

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
 * answered 401: the app asks the API who is signed in, and a signed-out visitor gets 401 for that by design. For a dealership user
 * (`dealerUser`), also the 403 from `/ops/me`: the app asks the staff probe first, and it refuses a dealership user's session by design.
 */
async function watch(page: Page, { dealerUser = false }: { dealerUser?: boolean } = {}): Promise<Problems> {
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
    const expectedStaffProbe = dealerUser && text.includes("status of 403") && path === "/ops/me";
    if (!expected401 && !expectedStaffProbe) problems.messages.push(`${text} (${message.location().url})`);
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

// Live chat on the production build (the hubs over the API's own address, as browsers open them there): a test dealer's administrator
// writes to support; the staff inbox shows the dealer waiting without a reload; staff reply; the administrator sees the reply without a
// reload. Each change is proven to come from a push (watchChatPush). One operator sign-in (the setup project's) and one staff send,
// well within the operator sign-in limit and the staff send budget (30 a minute). The test dealer is closed at the end.
test.describe("live chat on the production build", () => {
  test.describe.configure({ mode: "serial", timeout: 180_000 });

  const live = { timeout: 15_000 };
  const run = runId();
  const fromDealer = `E2E test message from the dealership on the production build, not a real conversation (${run})`;
  const fromStaff = `E2E test reply from DealerDynamo on the production build, not a real conversation (${run})`;

  let dealer: TestDealer | undefined;
  let admin: DealerAdmin;
  let staffContext: BrowserContext | undefined;
  let adminContext: BrowserContext | undefined;
  let staff: Page;
  let dealerPage: Page;

  test.beforeAll(async ({ browser }) => {
    staffContext = await browser.newContext({ storageState: productionStorageState });
    staff = await staffContext.newPage();
    watchSockets(staff);
    dealer = await createTestDealer(staff, "production chat");
    adminContext = await signedOutContext(browser);
    dealerPage = await adminContext.newPage();
    watchSockets(dealerPage);
    admin = await acceptInvitation(dealerPage, dealer);
    await signInAsDealerAdmin(dealerPage, admin);
  });

  test.afterAll(async () => {
    await adminContext?.close();
    // Closed, so the test dealer is never left waiting in the development inbox (best effort, with the staff page still signed in).
    if (dealer !== undefined && staffContext !== undefined && !staff.isClosed()) {
      await changeTestDealerStatus(staff, dealer, "Close").catch(() => undefined);
    }
    await staffContext?.close();
  });

  test("the administrator writes to support, staff see it waiting and reply, all without a reload", async () => {
    if (dealer === undefined) throw new Error("No test dealer was created.");
    const name = dealer.name;
    const staffProblems = await watch(staff);
    const dealerProblems = await watch(dealerPage, { dealerUser: true });
    const inboxRow = staff
      .getByRole("table", { name: "Dealerships with a support conversation, waiting first" })
      .getByRole("row")
      .filter({ has: staff.getByRole("link", { name, exact: true }) });

    // Both connections have answered their handshakes before anything is sent.
    await gotoWithHub(staff, "/chats", "/hubs/staff");
    await expect(staff.getByRole("heading", { level: 1, name: "Dealer chat" })).toBeVisible();
    const staffMark = await markWindow(staff);
    await gotoWithHub(dealerPage, "/chat/support", "/hubs/notifications");
    await expect(dealerPage.getByRole("heading", { level: 1, name: "DealerDynamo support" })).toBeVisible();
    const dealerMark = await markWindow(dealerPage);

    const staffPushed = watchChatPush(staff, "/hubs/staff", "support");
    const box = dealerPage.getByRole("textbox", { name: "Message" });
    await box.fill(fromDealer);
    await box.press("Enter");
    await expect(messageWith(dealerPage, fromDealer)).toContainText("You");
    await staffPushed.received();
    await expect(inboxRow).toContainText(/Waiting since /, live);
    await expectSameWindow(staff, staffMark, "the staff inbox");

    await inboxRow.getByRole("link", { name, exact: true }).click();
    await expect(staff.getByRole("heading", { level: 1, name: new RegExp(`^${escapeRegExp(name)}$`) })).toBeVisible();
    await expect(messageWith(staff, fromDealer)).toContainText(admin.name);
    const dealerPushed = watchChatPush(dealerPage, "/hubs/notifications", "message");
    await staff.getByRole("textbox", { name: "Message" }).fill(fromStaff);
    await staff.getByRole("textbox", { name: "Message" }).press("Enter");
    await expect(messageWith(staff, fromStaff)).toContainText("You");

    await dealerPushed.received();
    await expect(messageWith(dealerPage, fromStaff)).toContainText("DealerDynamo support", live);
    await expect(dealerPage.getByText(operatorEmail())).toHaveCount(0);
    await expectSameWindow(dealerPage, dealerMark, "the administrator's conversation");

    expect(staffProblems.messages).toEqual([]);
    expect(dealerProblems.messages).toEqual([]);
  });

  // People (user management) on the production build, under the CSP: the list, the invitation form with the client's own field problems
  // (nothing is sent) and the administrator's own page, with no console error or CSP violation. The same signed-in administrator.
  test("People, the invitation form and the administrator's own page load under the CSP with no console error", async () => {
    const problems = await watch(dealerPage, { dealerUser: true });
    await dealerPage.goto("/admin/people");
    await expect(dealerPage.getByRole("heading", { level: 1, name: "People" })).toBeVisible();
    await expect(dealerPage.getByText("You are the only person here.")).toBeVisible();

    await dealerPage.getByRole("link", { name: "Invite a person" }).click();
    await expect(dealerPage.getByRole("heading", { level: 1, name: "Invite a person" })).toBeVisible();
    await dealerPage.getByRole("button", { name: "Send invitation" }).click();
    await expect(dealerPage.getByRole("textbox", { name: /^Name/ })).toBeFocused();
    await expect(dealerPage.getByText("Make them an administrator or choose at least one role.")).toBeVisible();

    await dealerPage.getByRole("navigation", { name: "Breadcrumb" }).getByRole("link", { name: "People" }).click();
    await dealerPage.getByRole("link", { name: admin.name }).click();
    await expect(dealerPage.getByRole("heading", { level: 1, name: admin.name })).toBeVisible();
    await expect(dealerPage.getByText("You cannot deactivate yourself. Another administrator must do it.")).toBeVisible();
    await dealerPage.getByRole("button", { name: "Edit", exact: true }).click();
    await expect(dealerPage.getByRole("heading", { level: 2, name: `Edit ${admin.name}` })).toBeFocused();

    expect(problems.messages).toEqual([]);
  });
});
