import { expect, type Locator, type Page } from "@playwright/test";
import type { TestDealer } from "./dealers";

/** The view-as banner's region (the area shell names it "Viewing as the dealer"). */
export function viewAsBanner(page: Page): Locator {
  return page.getByRole("region", { name: "Viewing as the dealer" });
}

/**
 * "View as dealer admin" for `dealer`: its accessible name is "View as dealer admin, {dealer}". Chrome names it "View as dealer admin ,
 * {dealer}" (the visually hidden ", {dealer}" is positioned, so Chrome pads it with a space), hence the optional space.
 */
export function viewAsButton(scope: Page | Locator, dealer: TestDealer): Locator {
  return scope.getByRole("button", { name: new RegExp(`^View as dealer admin ?, ${escapeRegExp(dealer.name)}$`) });
}

function escapeRegExp(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

/** Starts viewing as `dealer` from its page with `reason`, and ends on the area's overview with the banner. */
export async function startViewAs(page: Page, dealer: TestDealer, reason: string): Promise<void> {
  await page.goto(dealer.path);
  await viewAsButton(page, dealer).click();
  const dialog = page.getByRole("dialog", { name: `View ${dealer.name} as dealer admin` });
  await dialog.getByLabel("Reason").fill(reason);
  await dialog.getByRole("button", { name: "Start viewing" }).click();
  await expect(page).toHaveURL(new RegExp(`/view-as/${dealer.id}$`));
  await expect(viewAsBanner(page)).toBeVisible();
}

/** "Stop and return to staff console", then back on the dealer's page. */
export async function stopViewAs(page: Page, dealer: TestDealer): Promise<void> {
  await viewAsBanner(page).getByRole("button", { name: "Stop and return to staff console" }).click();
  // The dealer's page opens on one of its tabs, which may carry its own query (the texting wizard's step, for example).
  await expect(page).toHaveURL(new RegExp(`^[^?#]*://[^/]+${dealer.path}(/[a-z]+)?(\\?[^#]*)?$`));
  await expect(page.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
}
