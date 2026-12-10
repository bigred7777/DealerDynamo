import { expect, test } from "@playwright/test";
import { createTestDealer } from "./support/dealers";

// Scenario 3: change a contract limit with a reason and see the new value in the table.
test("staff change a contract limit with a reason and see it in the table", async ({ page }) => {
  const dealer = await createTestDealer(page, "limits");
  await page.goto(`${dealer.path}/limits`);
  const texting = page.getByRole("table", { name: "Texting" });
  const allowance = texting.getByRole("row").filter({ has: page.getByRole("rowheader", { name: /^Monthly text allowance/ }) });
  await expect(allowance.getByText("No limit", { exact: true })).toBeVisible();

  await allowance.getByRole("button", { name: "Change monthly text allowance for the whole group" }).click();
  await page.getByLabel("New value").fill("1250");
  await page.getByLabel("Contract reference").fill("E2E-CONTRACT-001");
  await page.getByLabel("Reason").fill("End-to-end test: raising the test dealer's allowance");
  await page.getByRole("button", { name: "Save change" }).click();

  await expect(page.getByRole("button", { name: "Save change" })).toBeHidden();
  await expect(allowance.getByText("1,250 texts", { exact: true })).toBeVisible();
});
