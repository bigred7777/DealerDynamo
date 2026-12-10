import { expect, test } from "@playwright/test";
import { operatorEmail, signInAsOperator } from "./support/operator";

// Scenario 1: sign in as the development operator (two-factor included), see the seeded dealer, sign out.
test.use({ storageState: { cookies: [], origins: [] } });

test("operator signs in, sees the seeded dealer and signs out", async ({ page }) => {
  await signInAsOperator(page);

  await expect(page).toHaveTitle("Dealers · DealerDynamo");
  await expect(page.getByText(`Signed in as ${operatorEmail()}`)).toBeVisible();
  const table = page.getByRole("table", { name: "Dealers" });
  await expect(table.getByRole("rowheader", { name: "Demo Auto Group" })).toBeVisible();

  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();

  // Signed out for real: the dealer list sends the browser back to sign in.
  await page.goto("/dealers");
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
});
