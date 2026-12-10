import { expect, test } from "@playwright/test";
import { createTestDealer, findInDealerList } from "./support/dealers";

// Scenario 2: create a dealer (it starts on Trial), open it, suspend it with a reason, see Suspended in the list, reactivate it
// (Reactivate makes it Active).
test("staff create a dealer, suspend it with a reason and reactivate it", async ({ page }) => {
  const dealer = await createTestDealer(page, "status");
  // A new dealer starts on Trial.
  await expect(page.locator("main").getByText("Trial", { exact: true })).toBeVisible();

  await page.getByRole("button", { name: "Change status" }).click();
  await page.getByRole("group", { name: "Change status" }).getByRole("button", { name: "Suspend" }).click();
  const suspend = page.getByRole("dialog", { name: "Suspend dealer" });
  await expect(suspend).toBeVisible();
  await suspend.getByLabel("Reason").fill("End-to-end test: suspending a test dealer");
  await suspend.getByRole("button", { name: "Suspend dealer" }).click();
  await expect(suspend).toBeHidden();
  await expect(page.locator("main").getByText("Suspended", { exact: true })).toBeVisible();

  const row = await findInDealerList(page, dealer.name);
  await expect(row.getByText("Suspended", { exact: true })).toBeVisible();

  await row.getByRole("link", { name: dealer.name }).click();
  await expect(page.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  await page.getByRole("button", { name: "Change status" }).click();
  await page.getByRole("group", { name: "Change status" }).getByRole("button", { name: "Reactivate" }).click();
  const reactivate = page.getByRole("dialog", { name: "Reactivate dealer" });
  await reactivate.getByLabel("Reason").fill("End-to-end test: reactivating the test dealer");
  await reactivate.getByRole("button", { name: "Reactivate dealer" }).click();
  await expect(reactivate).toBeHidden();
  await expect(page.locator("main").getByText("Active", { exact: true })).toBeVisible();

  const after = await findInDealerList(page, dealer.name);
  await expect(after.getByText("Active", { exact: true })).toBeVisible();
});
