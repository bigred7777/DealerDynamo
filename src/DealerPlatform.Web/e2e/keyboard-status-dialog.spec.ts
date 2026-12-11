import { expect, test, type Page } from "@playwright/test";
import { createTestDealer } from "./support/dealers";

// Scenario 5: keyboard only. Reach the status menu with Tab, open the status dialog, type in it, close it with Escape: focus goes back
// to the menu button and nothing changed.

async function tabTo(page: Page, name: string): Promise<void> {
  for (let presses = 0; presses < 40; presses++) {
    await page.keyboard.press("Tab");
    const focused = page.locator(":focus");
    if ((await focused.count()) === 1 && (await focused.innerText()).trim() === name) return;
  }
  throw new Error(`"${name}" was not reached with Tab.`);
}

test("the status dialog works with the keyboard alone and Escape returns focus to the menu button", async ({ page }) => {
  const dealer = await createTestDealer(page, "keyboard");
  // A fresh load of the dealer page: the keyboard walk starts from the top of the document.
  await page.goto(dealer.path);
  await expect(page.getByRole("heading", { level: 1, name: dealer.name })).toBeVisible();

  const menuButton = page.getByRole("button", { name: "Change status" });
  await tabTo(page, "Change status");
  await expect(menuButton).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(menuButton).toHaveAttribute("aria-expanded", "true");

  await tabTo(page, "Suspend");
  await page.keyboard.press("Enter");
  const dialog = page.getByRole("dialog", { name: "Suspend dealer" });
  await expect(dialog).toBeVisible();
  // Focus is on the dialog or inside it.
  const focusInDialog = page.locator('[role="dialog"]:focus, [role="dialog"] :focus');
  await expect(focusInDialog).toHaveCount(1);

  const reason = dialog.getByLabel("Reason");
  for (let presses = 0; presses < 20 && (await dialog.getByLabel("Reason").and(page.locator(":focus")).count()) === 0; presses++) {
    await page.keyboard.press("Tab");
    // Focus never leaves the open dialog.
    await expect(focusInDialog).toHaveCount(1);
  }
  await expect(reason).toBeFocused();
  await page.keyboard.type("Typed with the keyboard only");
  await expect(reason).toHaveValue("Typed with the keyboard only");

  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  await expect(menuButton).toBeFocused();
  await expect(menuButton).toHaveAttribute("aria-expanded", "false");
  // Nothing was saved: the new dealer is still on Trial.
  await expect(page.locator("main").getByText("Trial", { exact: true })).toBeVisible();
});
