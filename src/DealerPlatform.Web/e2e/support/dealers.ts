import { randomBytes } from "node:crypto";
import { expect, type Locator, type Page } from "@playwright/test";
import { localTarget } from "../../config/e2eTarget";

/**
 * Test dealers. Every dealer a spec creates has a made-up name that says it is a test dealer and carries a run id, so it is easy to
 * find (search "E2E test") and never collides with an earlier run. Nothing depends on a previous run's data.
 */

/** A short id for this run of the suite, plus a random part so two specs never pick the same name. */
export function uniqueId(): string {
  return `${Date.now().toString(36)}${randomBytes(2).toString("hex")}`;
}

export interface TestDealer {
  name: string;
  /** The dealer's id (as in its page's address). */
  id: string;
  /** The dealer page's address path, `/dealers/{id}`, without the tab. */
  path: string;
  /** The first (and only) store's name. */
  storeName: string;
  /** The first administrator's name and address (an `example.com` address: nothing is ever sent there). */
  adminName: string;
  adminEmail: string;
  /** The first administrator's person id, from the create-dealer answer (`adminUserId`). */
  adminUserId: string;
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
  const storeName = `E2E test store ${id}`;
  await page.getByLabel("First store name").fill(storeName);
  await page.getByLabel("Dealer code").fill(`E2E-${id}`);
  await page.getByLabel("Time zone").selectOption("Eastern Standard Time");
  await page.getByLabel("Plan").selectOption("crm");
  const adminName = "E2E Test Admin";
  const adminEmail = `e2e-admin-${id}@example.com`;
  await page.getByLabel("Administrator's name").fill(adminName);
  await page.getByLabel("Administrator's email address").fill(adminEmail);
  const answer = page.waitForResponse(
    (response) => response.request().method() === "POST" && new URL(response.url()).pathname.endsWith("/ops/tenants"),
  );
  await page.getByRole("button", { name: "Create dealer" }).click();
  const created = (await (await answer).json()) as { adminUserId?: unknown };
  if (typeof created.adminUserId !== "string") throw new Error("The create-dealer answer carried no adminUserId.");
  const adminUserId = created.adminUserId;

  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  const match = /^\/dealers\/([0-9a-f-]{36})/i.exec(new URL(page.url()).pathname);
  if (match === null) throw new Error(`Creating the dealer did not open its page: ${page.url()}`);
  const tenantId = match[1] ?? "";
  return { name, id: tenantId, path: `/dealers/${tenantId}`, storeName, adminName, adminEmail, adminUserId };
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

/** Changes one yes/no contract limit of the whole group to `value` ("true" or "false"), with a made-up contract reference and a reason. */
export async function changeGroupYesNoLimit(page: Page, dealer: TestDealer, table: string, row: RegExp, label: string, value: string): Promise<void> {
  await page.goto(`${dealer.path}/limits`);
  const limit = page
    .getByRole("table", { name: table })
    .getByRole("row")
    .filter({ has: page.getByRole("rowheader", { name: row }) });
  await limit.getByRole("button", { name: `Change ${label} for the whole group` }).click();
  await page.getByLabel("New value").selectOption(value);
  await page.getByLabel("Contract reference").fill("E2E-CONTRACT-003");
  await page.getByLabel("Reason").fill(`End-to-end test: ${label} for the test dealer`);
  await page.getByRole("button", { name: "Save change" }).click();
  await expect(page.getByRole("button", { name: "Save change" })).toBeHidden();
}

/** An obviously made-up Twilio Account SID (letters and digits, as the server accepts; not shaped like a real one). */
export const fakeAccountSid = "E2ETESTACCOUNT0001";

/**
 * Texting with the dealer's own Twilio account, up to a Draft connection that has no keys: texting in the contract, the account limit
 * set to the dealer's own, then the wizard's "Twilio account" step with `fakeAccountSid`. No key is ever entered, and nothing reaches
 * Twilio (the step creates nothing in the dealer's account).
 */
export async function dealerOwnedTextingWithoutKeys(page: Page, dealer: TestDealer): Promise<void> {
  await changeGroupYesNoLimit(page, dealer, "Texting", /^Texting included/, "texting included", "true");
  await changeGroupYesNoLimit(page, dealer, "Texting", /^Account/, "account", "true");
  await page.goto(`${dealer.path}/texting`);
  const panel = page.getByRole("region", { name: "Step 1: Twilio account" });
  await panel.getByLabel("Account SID").fill(fakeAccountSid);
  await panel.getByRole("button", { name: "Save the Twilio account" }).click();
  const dialog = page.getByRole("dialog", { name: `Save ${fakeAccountSid} as ${dealer.name}'s own Twilio account?` });
  await dialog.getByRole("button", { name: "Save the Twilio account" }).click();
  await expect(panel.getByText("The dealer's Twilio account was saved. Enter its keys next.")).toBeVisible();
}

/**
 * Changes the test dealer's status from its page, with a made-up reason: "Suspend", "Reactivate" or "Close" (Close also asks for the
 * dealer's name typed in full, and cannot be undone: used only to retire a test dealer at the end of a spec). Ends with the new status
 * shown on the dealer's page.
 */
export async function changeTestDealerStatus(page: Page, dealer: TestDealer, action: "Suspend" | "Reactivate" | "Close"): Promise<void> {
  const shown = { Suspend: "Suspended", Reactivate: "Active", Close: "Closed" } as const;
  await page.goto(dealer.path);
  await expect(page.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();
  await page.getByRole("button", { name: "Change status" }).click();
  await page.getByRole("group", { name: "Change status" }).getByRole("button", { name: action }).click();
  const dialog = page.getByRole("dialog", { name: `${action} dealer` });
  await expect(dialog).toBeVisible();
  await dialog.getByRole("textbox", { name: /Reason/ }).fill(`End-to-end test: ${action.toLowerCase()} the test dealer`);
  if (action === "Close") await dialog.getByRole("textbox", { name: /Type the dealer's name/ }).fill(dealer.name);
  await dialog.getByRole("button", { name: `${action} dealer` }).click();
  await expect(dialog).toBeHidden();
  await expect(page.locator("main").getByText(shown[action], { exact: true }).first()).toBeVisible();
}
