// @vitest-environment node
import { readdirSync, readFileSync, statSync } from "node:fs";
import { join, relative, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * The SignalR client opens the app's one realtime connection, from `src/api/realtime.ts`. ESLint refuses the import everywhere else
 * (eslint.config.js); this checks the same on the sources themselves, test files included (tests drive the fake from
 * src/test/fakeRealtime.ts and never load the library), for every way of naming a module: import, export ... from, a side-effect
 * import, import() and require().
 */
const root = fileURLToPath(new URL("..", import.meta.url));
const src = join(root, "src");

function sourceFiles(folder: string): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name);
    if (statSync(path).isDirectory()) return sourceFiles(path);
    return /\.[cm]?[jt]sx?$/.test(name) ? [path] : [];
  });
}

/** Every module specifier a source names. */
function specifiers(source: string): string[] {
  return [
    ...source.matchAll(/\b(?:import|export)\s[^"'`;]*?\bfrom\s*["'`]([^"'`]+)["'`]/g),
    ...source.matchAll(/\bimport\s*["'`]([^"'`]+)["'`]/g),
    ...source.matchAll(/\bimport\s*\(\s*["'`]([^"'`]+)["'`]/g),
    ...source.matchAll(/\brequire\s*\(\s*["'`]([^"'`]+)["'`]/g),
  ].map((m) => m[1] ?? "");
}

/** The package by name, a file inside it, or either by its path inside node_modules. */
const isSignalR = (specifier: string) => /(^|\/)@microsoft\/signalr(\/|$)/.test(specifier);

describe("the realtime connection", () => {
  it("Only_the_realtime_module_imports_the_signalr_client", () => {
    const importers = sourceFiles(src)
      .filter((file) => specifiers(readFileSync(file, "utf8")).some(isSignalR))
      .map((file) => relative(root, file).split(sep).join("/"));
    expect(importers).toEqual(["src/api/realtime.ts"]);
  });

  it("the scan sees every way of naming the module", () => {
    for (const source of [
      'import { HubConnectionBuilder } from "@microsoft/signalr";',
      'import * as signalR from "@microsoft/signalr";',
      'import type { HubConnection } from "@microsoft/signalr";',
      'export { HubConnectionBuilder } from "@microsoft/signalr";',
      'export * from "@microsoft/signalr";',
      'import "@microsoft/signalr";',
      'const s = await import("@microsoft/signalr");',
      "const s = await import(`@microsoft/signalr`);",
      'const s = require("@microsoft/signalr");',
      'import { HttpConnection } from "@microsoft/signalr/dist/esm/HttpConnection";',
      'import { HubConnectionBuilder } from "../../node_modules/@microsoft/signalr";',
      'import { HubConnectionBuilder } from "/node_modules/@microsoft/signalr/dist/esm/index.js";',
      'const s = await import("../node_modules/@microsoft/signalr/dist/esm/index.js");',
    ]) {
      expect(specifiers(source).some(isSignalR), source).toBe(true);
    }
    expect(specifiers('import { x } from "@microsoft/signalr-protocol-msgpack";').some(isSignalR)).toBe(false);
    expect(specifiers('import { x } from "../node_modules/@microsoft/signalr-protocol-msgpack";').some(isSignalR)).toBe(false);
    expect(specifiers('import { x } from "not-@microsoft/signalr";').some(isSignalR)).toBe(false);
  });
});
