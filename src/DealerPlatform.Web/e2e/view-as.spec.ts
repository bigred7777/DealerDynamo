import { expect, test, type Locator, type Page } from "@playwright/test";
import { expectNoAxeViolations, scrollsSideways } from "./support/axe";
import { dealerAdminSession } from "./support/dealerAdmin";
import { operatorEmail } from "./support/operator";
import { createTestDealer, dealerOwnedTextingWithoutKeys, findInDealerList } from "./support/dealers";
import { startViewAs, stopViewAs, viewAsBanner, viewAsButton } from "./support/viewAs";

// Plan 7, staff viewing a dealer's administration area as the dealer. The operator is signed in (storage state); a dealer's
// administrator, where a scenario needs one, is signed in beside them in a second browser context.

// A sign-in may wait up to 30 seconds for a fresh authenticator code, so each test gets more time than the default.
test.describe.configure({ timeout: 120_000 });
// No trace: a failure would keep the view's session id, an invitation token and a throwaway password in test-results/.
test.use({ trace: "off" });

const reason = "End-to-end test: walking the test dealer through their settings";

/** The texting sender name row of the settings page, at the whole group. */
function senderNameRow(page: Page): Locator {
  return page
    .getByRole("table", { name: "Texting" })
    .getByRole("row")
    .filter({ has: page.getByRole("rowheader", { name: /^Texting sender name/ }) });
}

/** Whether `target` has focus now (no waiting). */
async function isFocused(target: Locator): Promise<boolean> {
  try {
    await expect(target).toBeFocused({ timeout: 1 });
    return true;
  } catch {
    return false;
  }
}

/** Presses Tab until `target` has focus (at most `limit` times), so a spec reaches a control the way a keyboard user does. */
async function tabTo(page: Page, target: Locator, limit = 60): Promise<void> {
  for (let i = 0; i < limit; i += 1) {
    if (await isFocused(target)) return;
    await page.keyboard.press("Tab");
  }
  throw new Error(`Tab did not reach the control within ${String(limit)} presses.`);
}

// Scenario 3: staff start "View as dealer admin" with a reason, see the banner, change a setting, stop, and are back on the dealer's
// page; the dealer's History (read by the dealer's administrator) shows "DealerDynamo staff".
test("staff view as the dealer, change a setting, stop, and the dealer's History shows DealerDynamo staff", async ({ page, browser }) => {
  const dealer = await createTestDealer(page, "view as");
  const dealerSide = await dealerAdminSession(browser, dealer);
  try {
    await startViewAs(page, dealer, reason);
    const banner = viewAsBanner(page);
    await expect(banner.getByText(`You are viewing as ${dealer.name}'s administrator.`)).toBeVisible();
    await expect(banner.getByText(/left, until /)).toBeVisible();

    await page.getByRole("link", { name: "Messaging settings" }).click();
    await expect(page.getByRole("heading", { level: 1, name: "Messaging settings" })).toBeVisible();
    const row = senderNameRow(page);
    await row.getByRole("button", { name: /^Change texting sender name/ }).click();
    await page.getByLabel("New value").fill("E2E Staff Motors");
    await page.getByRole("button", { name: "Save change" }).click();
    await expect(page.getByRole("button", { name: "Save change" })).toBeHidden();
    await expect(row.getByText("E2E Staff Motors", { exact: true })).toBeVisible();

    await stopViewAs(page, dealer);
    await expect(page.getByRole("region", { name: "Notifications" }).getByText(`You stopped viewing as ${dealer.name}.`)).toBeVisible();
    await expect(viewAsBanner(page)).toHaveCount(0);

    // The dealer's own History: the change by "DealerDynamo staff", never a staff member's name.
    await dealerSide.page.goto("/admin/history");
    await expect(dealerSide.page.getByRole("heading", { level: 1, name: "History" })).toBeVisible();
    await expect(dealerSide.page.getByText(/^DealerDynamo staff (set|changed) the setting "Texting sender name"/).first()).toBeVisible();
    await expect(dealerSide.page.getByText(operatorEmail())).toHaveCount(0);
  } finally {
    await dealerSide.context.close();
  }
});

// Scenario 4: while viewing as the dealer, the Messaging providers page has no key entry, for a connection that takes keys (the same page
// offers "Enter keys" to the dealer's own administrator).
test("while viewing as the dealer, the Messaging providers page has no key entry", async ({ page, browser }) => {
  const dealer = await createTestDealer(page, "view as keys");
  await dealerOwnedTextingWithoutKeys(page, dealer);

  const dealerSide = await dealerAdminSession(browser, dealer);
  try {
    await dealerSide.page.goto("/admin/providers");
    await expect(dealerSide.page.getByText("DealerDynamo set up this connection.")).toBeVisible();
    await expect(dealerSide.page.getByRole("button", { name: /^Enter keys/ })).toBeVisible();
  } finally {
    await dealerSide.context.close();
  }

  await startViewAs(page, dealer, reason);
  await page.getByRole("link", { name: "Messaging providers" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Messaging providers" })).toBeVisible();
  await expect(page.getByText("DealerDynamo set up this connection.")).toBeVisible();
  await expect(page.getByRole("button", { name: /keys/i })).toHaveCount(0);
  await expect(page.locator('input[type="password"]')).toHaveCount(0);
  await expectNoAxeViolations(page, "Messaging providers while viewing as the dealer");
  await stopViewAs(page, dealer);
});

// Scenario 5: keyboard only. Start a view from the dealer list, reach "Stop" in the banner and return.
test("keyboard only: start a view from the dealer list, reach Stop in the banner and return", async ({ page }) => {
  const dealer = await createTestDealer(page, "view as keyboard");
  await findInDealerList(page, dealer.name);

  const row = page.getByRole("row").filter({ has: page.getByRole("rowheader", { name: dealer.name }) });
  await tabTo(page, viewAsButton(row, dealer));
  await page.keyboard.press("Enter");
  const dialog = page.getByRole("dialog", { name: `View ${dealer.name} as dealer admin` });
  await expect(dialog).toBeVisible();
  await tabTo(page, dialog.getByLabel("Reason"));
  await page.keyboard.type(reason);
  await tabTo(page, dialog.getByRole("button", { name: "Start viewing" }));
  await page.keyboard.press("Enter");

  await expect(page).toHaveURL(new RegExp(`/view-as/${dealer.id}$`));
  const stop = viewAsBanner(page).getByRole("button", { name: "Stop and return to staff console" });
  await expect(stop).toBeVisible();
  await tabTo(page, stop);
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(new RegExp(`${dealer.path}(/[a-z]+)?$`));
  await expect(page.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
});

// Real-browser checks of the banner: from 1280 down to 1024 px wide it stays in one piece (no sideways scroll, Stop fully on screen) and
// passes axe with colour contrast; with forced colours (Windows High Contrast) the banner keeps a visible edge.
test("the view-as banner holds together from 1280 to 1024 px and in forced colours", async ({ page }) => {
  const dealer = await createTestDealer(page, "view as banner");
  await startViewAs(page, dealer, reason);
  const banner = viewAsBanner(page);
  const stop = banner.getByRole("button", { name: "Stop and return to staff console" });

  for (const width of [1280, 1152, 1024]) {
    await page.setViewportSize({ width, height: 800 });
    await expect(stop).toBeVisible();
    const box = await stop.boundingBox();
    expect(box, "Stop has a box").not.toBeNull();
    expect((box?.x ?? 0) + (box?.width ?? 0), `Stop fits at ${String(width)} px`).toBeLessThanOrEqual(width);
    expect(await scrollsSideways(page), `sideways scroll at ${String(width)} px`).toBe(false);
    await expectNoAxeViolations(page, `the view-as overview at ${String(width)} px`);
  }

  await page.emulateMedia({ forcedColors: "active" });
  // The banner's own box (the region's first child): its bottom border is what marks it off when forced colours drop the background.
  const box = banner.locator(":scope > *").first();
  await expect(box).toHaveCSS("border-bottom-style", "solid");
  await expect(box).toHaveCSS("border-bottom-width", "2px");
  await expect(stop).toBeVisible();
  await expectNoAxeViolations(page, "the view-as overview in forced colours", { forcedColors: true });
  await page.emulateMedia({ forcedColors: "none" });

  await stopViewAs(page, dealer);
});
