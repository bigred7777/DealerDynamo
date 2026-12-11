import { createRequire } from "node:module";
import { readFileSync } from "node:fs";
import { expect, type Page } from "@playwright/test";

/**
 * axe-core in the real browser, colour contrast included (jsdom cannot check contrast, so the unit tests' `vitest-axe` leaves it out).
 * The script is evaluated in the page, not added as a tag, so the page's Content-Security-Policy is not involved.
 */
const axeSource = readFileSync(createRequire(import.meta.url).resolve("axe-core/axe.min.js"), "utf8");

/** A violation as reported here: the rule, its impact and help text, and the elements it found. */
interface Violation {
  id: string;
  impact: string | null;
  help: string;
  nodes: string[];
}

// Evaluated in the page (the e2e project has no DOM types, so the page side is written as a string).
const runAxe = (withContrast: boolean) => `(async () => {
  const result = await window.axe.run(document, {
    runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] },
    rules: { "color-contrast": { enabled: ${String(withContrast)} } },
    resultTypes: ["violations"],
  });
  return result.violations.map((v) => ({ id: v.id, impact: v.impact, help: v.help, nodes: v.nodes.map((n) => JSON.stringify(n.target)) }));
})()`;

/**
 * Runs axe (WCAG 2.0 and 2.1, A and AA) on the page as it is now and fails with every violation found. In forced colours the system's
 * theme sets every colour, and axe mixes the authored text colour with the forced background there (it reported the menu's authored light
 * text on the forced white, while Chrome draws it black), so `forcedColors` leaves the contrast rule out and runs the rest.
 */
export async function expectNoAxeViolations(page: Page, what: string, options: { forcedColors?: boolean } = {}): Promise<void> {
  await page.evaluate(axeSource);
  const violations = await page.evaluate<Violation[]>(runAxe(options.forcedColors !== true));
  expect(violations, `axe violations on ${what}`).toEqual([]);
}

/** True when the page scrolls sideways (the console is laid out for 1024 to 1280 px). */
export async function scrollsSideways(page: Page): Promise<boolean> {
  return page.evaluate<boolean>("document.documentElement.scrollWidth > document.documentElement.clientWidth");
}
