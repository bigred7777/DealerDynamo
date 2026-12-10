// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { palette } from "../src/ui/palette";

// jsdom does not load CSS-module values, so the UI tests check contrast against src/ui/palette.ts. This test keeps tokens.css honest.
const css = readFileSync(new URL("../src/ui/tokens.css", import.meta.url), "utf8");

function declaredColours(source: string): Map<string, string> {
  const withoutComments = source.replace(/\/\*[\s\S]*?\*\//g, "");
  const declared = new Map<string, string>();
  for (const match of withoutComments.matchAll(/(--color-[a-z0-9-]+)\s*:\s*([^;]+);/g)) {
    const [, name, value] = match;
    if (name === undefined || value === undefined) continue;
    expect(declared.has(name), `${name} is declared more than once`).toBe(false);
    declared.set(name, value.trim().toLowerCase());
  }
  return declared;
}

describe("tokens.css", () => {
  const declared = declaredColours(css);

  it.each(Object.entries(palette))("declares %s as %s", (name, value) => {
    expect(declared.get(name)).toBe(value);
  });

  it("declares no colour that the palette module (and so the contrast table) does not know", () => {
    const unknown = [...declared.keys()].filter((name) => !(name in palette));
    expect(unknown).toEqual([]);
  });

  it("uses no colour literal outside the --color-* declarations", () => {
    const withoutComments = css.replace(/\/\*[\s\S]*?\*\//g, "");
    const outside = withoutComments.replace(/--color-[a-z0-9-]+\s*:\s*[^;]+;/g, "");
    expect(outside.match(/#[0-9a-f]{3,8}\b|rgba?\(|hsla?\(/gi) ?? []).toEqual([]);
  });

  it("loads nothing from another origin", () => {
    expect(css).not.toMatch(/@import|url\(/i);
  });
});
