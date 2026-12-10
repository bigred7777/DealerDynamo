// @vitest-environment node
import { existsSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { ESLint } from "eslint";
import { describe, expect, it } from "vitest";

// Screens write only through the client useAppMutation hands to a mutation function, which is bound to the session mutate() was
// called in. ESLint keeps the write-capable clients (`api`, `apiForSession`) out of every file but the few that sign in, sign out
// or implement the client, and keeps every other way of sending a request (fetch, XMLHttpRequest, sendBeacon) out of the app.
// These checks run the project's own ESLint configuration on small sources at real file paths.
const root = fileURLToPath(new URL("..", import.meta.url));
const eslint = new ESLint({ cwd: root });

const rules = ["no-restricted-imports", "no-restricted-syntax", "no-restricted-globals", "no-restricted-properties"];

/** The restriction messages for `source` linted as the file at `filePath`, which must exist; a source ESLint cannot read fails. */
async function restrictions(filePath: string, source: string): Promise<string[]> {
  expect(existsSync(join(root, filePath)), `${filePath} must exist: the configuration is chosen by path`).toBe(true);
  const [result] = await eslint.lintText(source, { filePath });
  expect(result).toBeDefined();
  const messages = result?.messages ?? [];
  expect(messages.filter((message) => message.fatal === true)).toEqual([]);
  return messages.filter((message) => message.ruleId !== null && rules.includes(message.ruleId)).map((message) => `${message.ruleId ?? ""}: ${message.message}`);
}

const screen = "src/app/Shell.tsx";
const featureScreen = "src/features/placeholder/DealerUserPlaceholderPage.tsx";
const signInPage = "src/features/auth/SignInPage.tsx";
const useApi = (path: string) => `import { api } from "${path}";\nvoid api;\n`;
const slow = 120_000;

describe("ESLint keeps the write-capable API clients out of screens", () => {
  it("a screen cannot import api, apiForSession or the tests' client", async () => {
    const source = 'import { api, apiForSession, clientForTests } from "../api/client";\nvoid api;\nvoid apiForSession;\nvoid clientForTests;\n';
    const messages = await restrictions(screen, source);
    expect(messages).toHaveLength(3);
    expect(messages[0]).toContain("no-restricted-imports");
    expect(messages[0]).toContain("useAppMutation");
    expect(messages[0]).toContain("readApi");
  }, slow);

  it.each([
    ["from a feature folder", featureScreen, useApi("../../api/client")],
    ["with the file extension", screen, useApi("../api/client.ts")],
    ["with a .js extension", screen, useApi("../api/client.js")],
    ["with a dot segment in the path", screen, useApi("../api/./client")],
    ["with several dot segments and an extension", featureScreen, useApi("../../api/././client.mjs")],
    ["under another name", screen, 'import { api as client } from "../api/client";\nvoid client;\n'],
    ["as a namespace", screen, 'import * as client from "../api/client";\nvoid client;\n'],
    ["as a default import", screen, 'import client from "../api/client";\nvoid client;\n'],
    ["by re-exporting it", screen, 'export { api } from "../api/client";\n'],
    ["by re-exporting everything", screen, 'export * from "../api/client";\n'],
  ])("a screen cannot import it %s", async (_, filePath, source) => {
    const messages = await restrictions(filePath, source);
    expect(messages).toHaveLength(1);
    expect(messages[0]).toContain("no-restricted-imports");
  }, slow);

  it.each([
    ["a plain path", 'export const load = () => import("../api/client");\n'],
    ["a dot segment", 'export const load = () => import("../api/./client");\n'],
    ["an extension", 'export const load = () => import("../api/client.js");\n'],
    ["await and destructuring", 'export async function load() {\n  const { api } = await import("../api/client");\n  return api;\n}\n'],
  ])("a screen cannot import it dynamically: %s", async (_, source) => {
    const messages = await restrictions(screen, source);
    expect(messages).toHaveLength(1);
    expect(messages[0]).toContain("no-restricted-syntax");
  }, slow);

  it("a screen can import the read-only client and the types", async () => {
    const source = 'import { readApi, type ApiClient } from "../api/client";\nvoid readApi;\nexport type T = ApiClient;\n';
    expect(await restrictions(screen, source)).toEqual([]);
  }, slow);

  it("other files in the client's folder and the test support folder cannot import or pass on api", async () => {
    expect(await restrictions("src/api/etag.ts", useApi("./client"))).toHaveLength(1);
    expect(await restrictions("src/api/etag.ts", 'export { api } from "./client";\n')).toHaveLength(1);
    expect(await restrictions("src/api/problem.ts", 'export * from "./client";\n')).toHaveLength(1);
    expect(await restrictions("src/api/problem.ts", 'export { api } from "././client.ts";\n')).toHaveLength(1);
    expect(await restrictions("src/api/queryClient.ts", 'export const load = () => import("./client");\n')).toHaveLength(1);
    expect(await restrictions("src/api/useAppMutation.ts", 'export { apiForSession } from "./client";\n')).toHaveLength(1);
    expect(await restrictions("src/api/useAppMutation.ts", 'export const load = () => import("./client");\n')).toHaveLength(1);
    expect(await restrictions("src/test/render.tsx", useApi("../api/client"))).toHaveLength(1);
    expect(await restrictions("src/test/render.tsx", 'export { api } from "../api/client";\n')).toHaveLength(1);
  }, slow);

  it("the files that may use api (sign-in pages, sign-out, useAppMutation) can import it", async () => {
    expect(await restrictions(signInPage, useApi("../../api/client"))).toEqual([]);
    expect(await restrictions("src/app/AuthProvider.tsx", useApi("../api/client"))).toEqual([]);
    expect(await restrictions("src/api/useAppMutation.ts", 'import { apiForSession } from "./client";\nvoid apiForSession;\n')).toEqual([]);
  }, slow);

  it.each([
    ["a re-export from the module", 'export { api } from "../../api/client";\n'],
    ["a re-export of everything", 'export * from "../../api/client";\n'],
    ["an export of the imported name", 'import { api } from "../../api/client";\nexport { api };\n'],
    ["an export under another name", 'import { api } from "../../api/client";\nexport { api as client };\n'],
    ["a dynamic import", 'export const load = () => import("../../api/client");\n'],
  ])("but they cannot pass it on: %s", async (_, source) => {
    const messages = await restrictions(signInPage, source);
    expect(messages).toHaveLength(1);
    expect(messages[0]).toContain("no-restricted-syntax");
  }, slow);

  it("app files cannot import test support, where a re-export could hide", async () => {
    expect(await restrictions(screen, 'import { renderWithProviders } from "../test/render";\nvoid renderWithProviders;\n')).toHaveLength(1);
    expect(await restrictions(featureScreen, 'import { server } from "../../test/server";\nvoid server;\n')).toHaveLength(1);
    expect(await restrictions(signInPage, 'import { server } from "../../test/server";\nvoid server;\n')).toHaveLength(1);
    expect(await restrictions("src/api/etag.ts", 'import { server } from "../test/server";\nvoid server;\n')).toHaveLength(1);
    // Tests and test support themselves can.
    expect(await restrictions("src/app/Shell.test.tsx", 'import { server } from "../test/server";\nvoid server;\n')).toEqual([]);
    expect(await restrictions("src/test/renderApp.tsx", 'import { renderWithProviders } from "./render";\nvoid renderWithProviders;\n')).toEqual([]);
  }, slow);

  it("useMutation stays restricted everywhere, the allowed files included", async () => {
    const source = 'import { useMutation } from "@tanstack/react-query";\nvoid useMutation;\n';
    expect(await restrictions(screen, source)).toHaveLength(1);
    expect(await restrictions(signInPage, source)).toHaveLength(1);
    expect(await restrictions("src/app/Shell.test.tsx", source)).toHaveLength(1);
  }, slow);
});

describe("ESLint keeps every other way of sending a request out of the app", () => {
  it.each([
    ["fetch", 'export const send = () => fetch("/ops/tenants", { method: "POST" });\n', "no-restricted-globals"],
    ["XMLHttpRequest", "export const make = () => new XMLHttpRequest();\n", "no-restricted-globals"],
    ["window.fetch", 'export const send = () => window.fetch("/ops/tenants");\n', "no-restricted-properties"],
    ["globalThis.fetch", 'export const send = () => globalThis.fetch("/ops/tenants");\n', "no-restricted-properties"],
    ["self.fetch", 'export const send = () => self.fetch("/ops/tenants");\n', "no-restricted-properties"],
    ["window.XMLHttpRequest", "export const make = () => new window.XMLHttpRequest();\n", "no-restricted-properties"],
    ["navigator.sendBeacon", 'export const send = () => navigator.sendBeacon("/ops/tenants", "test");\n', "no-restricted-properties"],
    ["fetch taken out of globalThis", "export const { fetch: send } = globalThis;\n", "no-restricted-properties"],
  ])("%s is refused in a screen, a sign-in page and the mutation hook", async (_, source, rule) => {
    for (const filePath of [screen, signInPage, "src/api/useAppMutation.ts", "src/api/queryClient.ts"]) {
      const messages = await restrictions(filePath, source);
      expect(messages, filePath).toHaveLength(1);
      expect(messages[0]).toContain(rule);
    }
  }, slow);

  it("the client itself and tests may call fetch", async () => {
    const source = 'export const send = () => globalThis.fetch("/ops/tenants");\nexport const other = () => fetch("/ops/tenants");\n';
    expect(await restrictions("src/api/client.ts", source)).toEqual([]);
    expect(await restrictions("src/api/client.test.ts", source)).toEqual([]);
  }, slow);
});
