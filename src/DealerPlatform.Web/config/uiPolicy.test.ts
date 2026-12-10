// @vitest-environment node
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

// The built app runs under a Content-Security-Policy with no 'unsafe-inline' for styles and nothing from other origins. These checks
// keep the UI primitives inside it: colours come from tokens.css only, no inline style props, no runtime style injection.
const uiRoot = fileURLToPath(new URL("../src/ui", import.meta.url));

function filesUnder(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    return entry.isDirectory() ? filesUnder(path) : [path];
  });
}

const files = filesUnder(uiRoot);
const modules = files.filter((file) => file.endsWith(".module.css"));
const sources = files.filter((file) => /\.tsx?$/.test(file) && !/\.test\.tsx?$/.test(file));

describe("UI primitives and the Content-Security-Policy", () => {
  it("has CSS modules and sources to check", () => {
    expect(modules.length).toBeGreaterThan(10);
    expect(sources.length).toBeGreaterThan(10);
  });

  it.each(modules)("%s uses token variables, not colour literals, and loads nothing", (file) => {
    const css = readFileSync(file, "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
    expect(css.match(/#[0-9a-f]{3,8}\b|rgba?\(|hsla?\(/gi) ?? []).toEqual([]);
    expect(css).not.toMatch(/@import|url\(/i);
  });

  it.each(sources)("%s sets no inline style and injects no style element", (file) => {
    const source = readFileSync(file, "utf8");
    expect(source).not.toMatch(/\bstyle\s*=/);
    expect(source).not.toMatch(/\.style\b/);
    expect(source).not.toMatch(/<style|createElement\(\s*["']style/);
    expect(source).not.toMatch(/dangerouslySetInnerHTML/);
  });
});
