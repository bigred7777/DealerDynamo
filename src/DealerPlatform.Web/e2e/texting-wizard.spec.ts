import { expect, test } from "@playwright/test";
import { createTestDealer } from "./support/dealers";

// Scenario 4: open the texting wizard and see the first step selected with the status the server gives it.
test("the texting wizard opens on its first step with the server's status", async ({ page }) => {
  const dealer = await createTestDealer(page, "texting");

  // A new dealer's contract has no texting; the wizard says so until it is added.
  await page.goto(`${dealer.path}/texting`);
  await expect(page.getByText("Texting is not in this dealer's contract, so there is nothing to set up yet.")).toBeVisible();

  await page.goto(`${dealer.path}/limits`);
  const included = page
    .getByRole("table", { name: "Texting" })
    .getByRole("row")
    .filter({ has: page.getByRole("rowheader", { name: /^Texting included/ }) });
  await included.getByRole("button", { name: "Change texting included for the whole group" }).click();
  await page.getByLabel("New value").selectOption("true");
  await page.getByLabel("Contract reference").fill("E2E-CONTRACT-002");
  await page.getByLabel("Reason").fill("End-to-end test: texting for the test dealer");
  await page.getByRole("button", { name: "Save change" }).click();
  await expect(page.getByRole("button", { name: "Save change" })).toBeHidden();

  await page.getByRole("navigation", { name: "Dealer sections" }).getByRole("link", { name: "Texting" }).click();
  const rail = page.getByRole("navigation", { name: "Texting setup steps" });
  const selected = rail.locator('button[aria-current="step"]');
  await expect(selected).toHaveCount(1);
  await expect(selected).toContainText("1. Business details");
  await expect(selected).toContainText("Not started");

  const panel = page.getByRole("region", { name: "Step 1: Business details" });
  await expect(panel.getByRole("heading", { level: 3, name: "Step 1: Business details" })).toBeVisible();
  await expect(panel.getByText("Not started")).toBeVisible();
});
