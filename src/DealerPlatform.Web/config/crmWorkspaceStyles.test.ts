// @vitest-environment node
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * A message body keeps its line breaks and a 1600-character text with no space wraps rather than running off the page (CRM daily work
 * Task 11). jsdom lays nothing out, so the rule is checked here; History.test.tsx checks a body carries the class.
 */
const stylesheet = fileURLToPath(new URL("../src/features/crm/workspace/History.module.css", import.meta.url));

describe("history styles", () => {
  it("A_message_body_keeps_its_line_breaks_and_wraps_anywhere", () => {
    const rule = /\.body\s*\{([^}]*)\}/.exec(readFileSync(stylesheet, "utf8"))?.[1] ?? "";
    expect(rule).toMatch(/white-space:\s*pre-wrap/);
    expect(rule).toMatch(/overflow-wrap:\s*anywhere/);
  });
});

const workStylesheet = fileURLToPath(new URL("../src/features/crm/workspace/Work.module.css", import.meta.url));

describe("tasks and appointments styles (Task 12)", () => {
  it("Typed_notes_keep_their_line_breaks_and_titles_and_notes_wrap_anywhere", () => {
    const css = readFileSync(workStylesheet, "utf8");
    const body = /\.body\s*\{([^}]*)\}/.exec(css)?.[1] ?? "";
    expect(body).toMatch(/white-space:\s*pre-wrap/);
    expect(body).toMatch(/overflow-wrap:\s*anywhere/);
    expect(/\.title\s*\{([^}]*)\}/.exec(css)?.[1] ?? "").toMatch(/overflow-wrap:\s*anywhere/);
  });
});
