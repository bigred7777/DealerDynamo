import { randomBytes } from "node:crypto";
import { expect, type Locator, type Page } from "@playwright/test";
import { localTarget } from "../../config/e2eTarget";

/**
 * Test dealers. Every dealer a spec creates has a made-up name that says it is a test dealer and carries a run id, so it is easy to
 * find (search "E2E test") and never collides with an earlier run. Nothing depends on a previous run's data.
 */

/** A short id for this run of the suite, plus a random part so two specs never pick the same name. */
function uniqueId(): string {
  return `${Date.now().toString(36)}${randomBytes(2).toString("hex")}`;
}

export interface TestDealer {
  name: string;
  /** The dealer page's address path, `/dealers/{id}`, without the tab. */
  path: string;
}

/** Creates a dealer through the New dealer page (CRM plan, Eastern Time) and ends on its page. */
export async function createTestDealer(page: Page, purpose: string): Promise<TestDealer> {
  const id = uniqueId();
  const name = `E2E test ${purpose} ${id}`;
  await page.goto("/dealers");
  // A dealer cannot be deleted: never created anywhere but this machine (the config checks the addresses too).
  localTarget(page.url(), "The page's address", process.env);
  await page.getByRole("link", { name: "New dealer" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "New dealer" })).toBeVisible();
  await page.getByLabel("Dealer group name").fill(name);
  await page.getByLabel("First store name").fill(`E2E test store ${id}`);
  await page.getByLabel("Dealer code").fill(`E2E-${id}`);
  await page.getByLabel("Time zone").selectOption("Eastern Standard Time");
  await page.getByLabel("Plan").selectOption("crm");
  await page.getByLabel("Administrator's name").fill("E2E Test Admin");
  await page.getByLabel("Administrator's email address").fill(`e2e-admin-${id}@example.com`);
  await page.getByRole("button", { name: "Create dealer" }).click();

  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  const match = /^\/dealers\/([0-9a-f-]{36})/i.exec(new URL(page.url()).pathname);
  if (match === null) throw new Error(`Creating the dealer did not open its page: ${page.url()}`);
  return { name, path: `/dealers/${match[1] ?? ""}` };
}

/** The dealer list's row for `name`, after searching for it. */
export async function findInDealerList(page: Page, name: string): Promise<Locator> {
  await page.goto("/dealers");
  await page.getByRole("searchbox", { name: "Search dealers" }).fill(name);
  await page.getByRole("searchbox", { name: "Search dealers" }).press("Enter");
  const row = page.getByRole("row").filter({ has: page.getByRole("rowheader", { name }) });
  await expect(row).toBeVisible();
  return row;
}
