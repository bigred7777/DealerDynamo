import { expect, test, type BrowserContext, type Page } from "@playwright/test";
import { expectNoAxeViolations, scrollsSideways } from "./support/axe";
import { dealerAdminSession, type DealerAdmin } from "./support/dealerAdmin";
import { createTestDealer, type TestDealer } from "./support/dealers";

// Plan 7, the dealer's own administration area. One test dealer for the file: its first administrator is created in the first test and
// used by the next ones (each sign-in needs its own authenticator code, so the account is made once).
// A sign-in may wait up to 30 seconds for a fresh authenticator code, so each test gets more time than the default.
test.describe.configure({ mode: "serial", timeout: 120_000 });
// No trace: a failure would keep the invitation token and the administrator's throwaway password in test-results/.
test.use({ trace: "off" });

let dealer: TestDealer;
let adminContext: BrowserContext | undefined;
let adminPage: Page;
let admin: DealerAdmin;

test.afterAll(async () => {
  await adminContext?.close();
});

/** The area's pages, in menu order, with their headings. */
const areaPages = [
  { path: "/admin", heading: "Overview" },
  { path: "/admin/people", heading: "People" },
  { path: "/admin/onboarding", heading: "Onboarding progress" },
  { path: "/admin/providers", heading: "Messaging providers" },
  { path: "/admin/settings", heading: "Messaging settings" },
  { path: "/admin/limits", heading: "Contract and limits" },
  { path: "/admin/usage", heading: "Usage" },
  { path: "/admin/history", heading: "History" },
] as const;

/** The texting sender name row's Change button, at the whole group. */
async function changeTextingSenderName(page: Page, value: string): Promise<void> {
  const row = page
    .getByRole("table", { name: "Texting" })
    .getByRole("row")
    .filter({ has: page.getByRole("rowheader", { name: /^Texting sender name/ }) });
  await row.getByRole("button", { name: /^Change texting sender name/ }).click();
  await page.getByLabel("New value").fill(value);
  await page.getByRole("button", { name: "Save change" }).click();
  await expect(page.getByRole("button", { name: "Save change" })).toBeHidden();
  await expect(row.getByText(value, { exact: true })).toBeVisible();
}

// Scenario 1: staff create a dealer; the invitation is read from the development mail folder; the administrator sets a password, sets
// up the authenticator and lands on /admin with the dealer's name in the menu.
test("a new dealer's administrator accepts the invitation and lands on their area", async ({ page, browser }) => {
  dealer = await createTestDealer(page, "dealer admin");
  ({ context: adminContext, page: adminPage, admin } = await dealerAdminSession(browser, dealer));

  await expect(adminPage).toHaveURL(/\/admin$/);
  await expect(adminPage.getByRole("heading", { level: 1, name: "Overview" })).toBeVisible();
  // The side menu's name line says "{dealer} Admin" (inside the header that holds the main menu, not the page's own headings).
  const sidebar = adminPage.getByRole("banner").filter({ has: adminPage.getByRole("navigation", { name: "Main menu" }) });
  await expect(sidebar.getByText(`${dealer.name} Admin`, { exact: true })).toBeVisible();
  await expect(adminPage.getByRole("button", { name: "Sign out" })).toBeVisible();
});

// Scenario 2: the administrator changes a messaging setting and sees it in History as their own change.
test("the administrator changes a messaging setting and sees it in History as their own change", async () => {
  await adminPage.goto("/admin/settings");
  await expect(adminPage.getByRole("heading", { level: 1, name: "Messaging settings" })).toBeVisible();
  await changeTextingSenderName(adminPage, "E2E Test Motors");

  await adminPage.getByRole("link", { name: "History" }).click();
  await expect(adminPage.getByRole("heading", { level: 1, name: "History" })).toBeVisible();
  await expect(adminPage.getByText(new RegExp(`^${admin.name} (set|changed) the setting "Texting sender name"`)).first()).toBeVisible();
});

// Accessibility in a real browser: every page of the area, axe with colour contrast, at the widest and the narrowest width the console is
// laid out for, with no sideways scroll.
test("every page of the dealer's area passes axe in a real browser at 1280 and 1024 px", async () => {
  for (const width of [1280, 1024]) {
    await adminPage.setViewportSize({ width, height: 900 });
    for (const { path, heading } of areaPages) {
      await adminPage.goto(path);
      await expect(adminPage.getByRole("heading", { level: 1, name: heading })).toBeVisible();
      // Wait for the page's reads: no loading line left.
      await expect(adminPage.getByText(/^Loading /)).toHaveCount(0);
      await expectNoAxeViolations(adminPage, `${path} at ${String(width)} px`);
      expect(await scrollsSideways(adminPage), `${path} scrolls sideways at ${String(width)} px`).toBe(false);
    }
  }
});
