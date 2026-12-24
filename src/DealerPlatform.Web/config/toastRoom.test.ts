// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

// jsdom lays nothing out, so the rules are read: while toasts show, the page and an open dialog keep the same room below their content.
const read = (path: string) => readFileSync(new URL(`../src/ui/${path}`, import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
const rule = (css: string, selector: string) => new RegExp(`(?:^|\\})\\s*${selector.replace(/[.]/g, "\\.")}\\s*\\{([^}]*)\\}`).exec(css)?.[1] ?? "";

describe("the room kept for toasts", () => {
  it("is one length, set only while toasts show", () => {
    const toast = read("Toast/Toast.module.css");
    expect(rule(toast, ".roomForToasts")).toMatch(/--toast-room:\s*calc\(/);
    expect(rule(toast, ".roomForToasts")).toMatch(/scroll-padding-bottom:\s*var\(--toast-room\)/);
    expect(rule(toast, ".roomForToasts main")).toMatch(/padding-bottom:\s*var\(--toast-room\)/);
  });

  it("is kept by a dialog's backdrop too, so its last buttons can be scrolled clear of a toast that stays", () => {
    const backdrop = rule(read("Dialog/Dialog.module.css"), ".backdrop");
    expect(backdrop).toMatch(/padding-bottom:\s*calc\(var\(--space-4\) \+ var\(--toast-room, 0px\)\)/);
    expect(backdrop).toMatch(/scroll-padding-bottom:\s*var\(--toast-room, 0px\)/);
  });
});
