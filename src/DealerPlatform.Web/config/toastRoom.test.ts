// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

// jsdom lays nothing out, so the rules are read: while toasts show, the page and an open dialog keep the same room below their content.
const read = (path: string) => readFileSync(new URL(`../src/ui/${path}`, import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
const rule = (css: string, selector: string) => new RegExp(`(?:^|\\})\\s*${selector.replace(/[.()]/g, "\\$&")}\\s*\\{([^}]*)\\}`).exec(css)?.[1] ?? "";

describe("the room kept for toasts", () => {
  it("is one length, set only while toasts show", () => {
    const toast = read("Toast/Toast.module.css");
    expect(rule(toast, ".roomForToasts")).toMatch(/--toast-room:\s*calc\(/);
    expect(rule(toast, ".roomForToasts")).toMatch(/scroll-padding-bottom:\s*var\(--toast-room\)/);
    expect(rule(toast, ".roomForToasts main")).toMatch(/padding-bottom:\s*var\(--toast-room\)/);
  });

  it("is not needed beside a dialog where the window has space: the toasts are narrow enough to stand next to it", () => {
    const css = read("Toast/Toast.module.css");
    const beside = /@media \(min-width: 64rem\) \{\s*:global\(body\):has\(:global\(\[role="dialog"\]\)\) \.list \{([^}]*)\}/.exec(css)?.[1] ?? "";
    // The dialog's width is one token, so the two cannot drift apart.
    expect(read("tokens.css")).toMatch(/--dialog-width:\s*\d+rem;/);
    expect(rule(read("Dialog/Dialog.module.css"), ".dialog")).toMatch(/max-width:\s*var\(--dialog-width\)/);
    // Half of what the centred dialog leaves, less the gap on either side.
    expect(beside).toContain("calc((100vw - var(--dialog-width)) / 2 - var(--space-4) * 2)");
  });

  it("grows with the number of toasts, up to the four that can show", () => {
    const toast = read("Toast/Toast.module.css");
    for (const n of [2, 3, 4]) expect(rule(toast, `.roomForToasts:has(.toast:nth-child(${String(n)}))`)).toMatch(/--toast-room:\s*calc\(/);
  });

  it("is kept after a dialog, in a row of its own, so its last buttons can be scrolled clear and it does not move", () => {
    const dialog = read("Dialog/Dialog.module.css");
    const backdrop = rule(dialog, ".backdrop");
    expect(backdrop).toMatch(/grid-template-rows:\s*minmax\(100%, auto\)/);
    expect(backdrop).toMatch(/scroll-padding-bottom:\s*var\(--toast-room, 0px\)/);
    // The room is no part of what the dialog is centred in, and the scroll bar it brings takes no width.
    expect(backdrop).not.toMatch(/padding-bottom:\s*calc/);
    expect(backdrop).toMatch(/scrollbar-gutter:\s*stable/);
    expect(rule(dialog, ".backdrop::after")).toMatch(/height:\s*var\(--toast-room, 0px\)/);
    // Not where the toasts stand beside the dialog: the backdrop would scroll for nothing.
    expect(dialog).toMatch(/@media \(min-width: 64rem\) \{\s*\.backdrop \{\s*--toast-room: 0px;\s*\}\s*\}/);
  });
});
