// @vitest-environment node
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * The dashboard's status line ("Showing ... Figures as of ...") is emptied while a read runs, so every Refresh is announced. Once
 * figures are shown it must keep one line's height, or the figures under it jump up and back (Task 17 review m4, Task 18 review m1).
 * jsdom lays nothing out, so the rules are checked here; DashboardPage.test.tsx checks the line carries `data-holds-height` with data.
 */
const stylesheet = fileURLToPath(new URL("../src/features/crm/dashboard/DashboardPage.module.css", import.meta.url));
const css = () => readFileSync(stylesheet, "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
/** The declarations of the rule whose selector is exactly `selector`, or undefined when there is none. */
function rule(selector: string): string | undefined {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  return new RegExp(`(?:^|\\})\\s*${escaped}\\s*\\{([^}]*)\\}`).exec(css())?.[1];
}

describe("dashboard status line styles", () => {
  it("Once_figures_are_shown_the_status_line_keeps_one_line_s_height_while_empty", () => {
    expect(rule(".status[data-holds-height]")).toMatch(/min-height:\s*calc\(\s*var\(--font-size-md\)\s*\*\s*var\(--line-height-body\)\s*\)/);
    // The height is worked out from the line's own size: both are set on the line itself.
    expect(rule(".status")).toMatch(/font-size:\s*var\(--font-size-md\)/);
    expect(rule(".status")).toMatch(/line-height:\s*var\(--line-height-body\)/);
  });

  it("Only_an_empty_line_before_the_first_answer_is_taken_out_of_the_flow", () => {
    expect(rule(".status:empty:not([data-holds-height])")).toMatch(/position:\s*absolute/);
    // No rule takes every empty line (a held one included) out of the flow.
    expect(rule(".status:empty")).toBeUndefined();
    expect(css()).not.toMatch(/\.status\[data-holds-height\][^{]*\{[^}]*position:\s*absolute/);
  });
});
