// @vitest-environment node
import { readdirSync, statSync } from "node:fs";
import { join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * Two modules in one folder whose names differ only by letter case or by extension (`PeopleNotice.tsx` beside `peopleNotice.ts`) are
 * one name on Windows and macOS: an import of either resolves to whichever extension the bundler tries first, and the app fails to
 * load with "does not provide an export named ...". Linux, where the tests run, tells them apart, so nothing else catches it.
 */
const root = fileURLToPath(new URL("..", import.meta.url));

function modules(folder: string): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name);
    if (statSync(path).isDirectory()) return modules(path);
    return /\.tsx?$/.test(name) && !/\.(test|d)\.tsx?$/.test(name) ? [path] : [];
  });
}

/** The name an import would use, lower-cased: the path without its extension. */
function importName(path: string): string {
  return relative(root, path)
    .replace(/\.tsx?$/, "")
    .toLowerCase();
}

function clashes(paths: readonly string[]): string[][] {
  const byName = new Map<string, string[]>();
  for (const path of paths) byName.set(importName(path), [...(byName.get(importName(path)) ?? []), relative(root, path)]);
  return [...byName.values()].filter((group) => group.length > 1);
}

describe("module names", () => {
  it("finds a pair that differs only by case and extension", () => {
    expect(clashes([join(root, "src/a/PeopleNotice.tsx"), join(root, "src/a/peopleNotice.ts"), join(root, "src/a/other.ts")])).toEqual([
      [join("src", "a", "PeopleNotice.tsx"), join("src", "a", "peopleNotice.ts")],
    ]);
  });

  it("no two modules in src, e2e or config share a name on a file system that ignores case", () => {
    const all = ["src", "e2e", "config"].flatMap((folder) => modules(join(root, folder)));
    expect(all.length).toBeGreaterThan(100);
    expect(clashes(all)).toEqual([]);
  });
});
