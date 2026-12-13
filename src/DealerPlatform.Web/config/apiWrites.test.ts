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
const featureScreen = "src/features/dealers/DealerListPage.tsx";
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
    ["with a doubled slash", screen, useApi("../api//client")],
    ["with doubled slashes around a dot segment", featureScreen, useApi("../../api//.//client.ts")],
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
    ["a doubled slash", 'export const load = () => import("../api//client");\n'],
    ["await and destructuring", 'export async function load() {\n  const { api } = await import("../api/client");\n  return api;\n}\n'],
    ["a template literal", "export const load = () => import(`../api/client`);\n"],
    ["a variable", 'const where = "../api/client";\nexport const load = () => import(where);\n'],
    ["a joined string", 'export const load = () => import("../api/" + "client");\n'],
    ["import.meta.glob", 'export const all = import.meta.glob("../api/client.ts", { eager: true });\n'],
    ["import.meta.globEager", 'export const all = import.meta.globEager("../api/*.ts");\n'],
  ])("a screen cannot import it dynamically: %s", async (_, source) => {
    for (const filePath of [screen, "src/api/etag.ts", "src/test/render.tsx", signInPage]) {
      const messages = await restrictions(filePath, source);
      expect(messages, filePath).toHaveLength(1);
      expect(messages[0]).toContain("no-restricted-syntax");
    }
  }, slow);

  it("import() of another module by a plain string is still allowed", async () => {
    expect(await restrictions(screen, 'export const load = () => import("./paths");\n')).toEqual([]);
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
    ["a default export", 'import { api } from "../../api/client";\nexport default api;\n'],
    ["a default export of one method", 'import { api } from "../../api/client";\nexport default api.POST;\n'],
    ["an exported variable", 'import { api } from "../../api/client";\nexport const client = api;\n'],
    ["an alias exported later", 'import { api } from "../../api/client";\nconst client = api;\nexport { client };\n'],
    ["an exported method", 'import { api } from "../../api/client";\nexport const post = api.POST;\n'],
    ["exported destructured methods", 'import { api } from "../../api/client";\nexport const { POST } = api;\n'],
    ["a renamed import, exported", 'import { api as client } from "../../api/client";\nexport { client };\n'],
    ["a renamed import, in an exported variable", 'import { api as client } from "../../api/client";\nexport const c = client;\n'],
    ["a renamed import, only used", 'import { api as client } from "../../api/client";\nvoid client;\n'],
    ["a renamed apiForSession", 'import { apiForSession as make } from "../../api/client";\nexport { make };\n'],
    ["a namespace import", 'import * as client from "../../api/client";\nexport { client };\n'],
    ["a default import", 'import client from "../../api/client";\nexport { client };\n'],
    ["an assignment to something exported", 'import { api } from "../../api/client";\nexport const holder: { client?: unknown } = {};\nholder.client = api;\n'],
  ])("but they cannot pass it on: %s", async (_, source) => {
    const messages = await restrictions(signInPage, source);
    // `export *` is also reported for carrying clientForTests along: one or two messages.
    expect(messages.length).toBeGreaterThanOrEqual(1);
    expect(messages.length).toBeLessThanOrEqual(2);
    expect(messages.some((message) => message.includes("no-restricted-syntax"))).toBe(true);
  }, slow);

  it("in useAppMutation.ts the same holds for ./client", async () => {
    const renamed = await restrictions("src/api/useAppMutation.ts", 'import { apiForSession as make } from "./client";\nexport { make };\n');
    expect(renamed.some((message) => message.includes("under its own name"))).toBe(true);
    const namespace = await restrictions("src/api/useAppMutation.ts", 'import * as client from "./client";\nexport { client };\n');
    expect(namespace.some((message) => message.includes("by name"))).toBe(true);
    // A type import under another name is not the client.
    expect(await restrictions(signInPage, 'import type { ApiClient as Client } from "../../api/client";\nexport type T = Client;\n')).toEqual([]);
  }, slow);

  it("a new file in the auth folder is a screen like any other: only the named files may import api", async () => {
    // Existing auth files that do not import api today stand in for a file someone adds.
    for (const filePath of ["src/features/auth/request.ts", "src/features/auth/AuthLayout.tsx", "src/features/auth/signInFlow.ts"]) {
      expect(await restrictions(filePath, useApi("../../api/client")), filePath).toHaveLength(1);
      expect(await restrictions(filePath, 'export { api } from "../../api/client";\n'), filePath).toHaveLength(1);
    }
  }, slow);

  it("clientForTests is for test files only, the files that may use api included", async () => {
    const source = (path: string) => `import { clientForTests } from "${path}";\nvoid clientForTests;\n`;
    for (const filePath of [signInPage, "src/app/AuthProvider.tsx", screen, "src/test/render.tsx"]) {
      const messages = await restrictions(filePath, source(filePath === signInPage ? "../../api/client" : "../api/client"));
      expect(messages, filePath).toHaveLength(1);
      expect(messages[0]).toContain("no-restricted-imports");
    }
    expect(await restrictions("src/api/useAppMutation.ts", source("./client"))).toHaveLength(1);
    expect(await restrictions("src/api/etag.ts", source("./client"))).toHaveLength(1);
    expect(await restrictions("src/api/client.test.ts", source("./client"))).toEqual([]);
    expect(await restrictions("src/app/Shell.test.tsx", source("../api/client"))).toEqual([]);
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
    ["fetch", 'export const send = () => fetch("/ops/tenants", { method: "POST" });\n', "no-restricted-"],
    ["XMLHttpRequest", "export const make = () => new XMLHttpRequest();\n", "no-restricted-"],
    ["window.fetch", 'export const send = () => window.fetch("/ops/tenants");\n', "no-restricted-"],
    ["globalThis.fetch", 'export const send = () => globalThis.fetch("/ops/tenants");\n', "no-restricted-"],
    ["self.fetch", 'export const send = () => self.fetch("/ops/tenants");\n', "no-restricted-"],
    ["window.XMLHttpRequest", "export const make = () => new window.XMLHttpRequest();\n", "no-restricted-"],
    ["navigator.sendBeacon", 'export const send = () => navigator.sendBeacon("/ops/tenants", "test");\n', "no-restricted-"],
    ["fetch taken out of globalThis", "export const { fetch: send } = globalThis;\n", "no-restricted-"],
    ["window.navigator.sendBeacon", 'export const send = () => window.navigator.sendBeacon("/ops/tenants", "test");\n', "no-restricted-"],
    ["new window.WebSocket", 'export const open = () => new window.WebSocket("wss://other.example.test");\n', "no-restricted-"],
    ["window.EventSource", "export const Source = window.EventSource;\n", "no-restricted-"],
    ["globalThis.window.fetch", 'export const send = () => globalThis.window.fetch("/ops/tenants");\n', "no-restricted-"],
    ["document.defaultView.fetch", 'export const send = () => document.defaultView?.fetch("/ops/tenants");\n', "no-restricted-"],
    ["an alias of window", 'const w = window;\nexport const send = () => w.fetch("/ops/tenants");\n', "no-restricted-"],
    ["a computed name", 'export const send = () => window["fetch"]("/ops/tenants");\n', "no-restricted-"],
    ["fetch taken out of an alias", "const w = window;\nexport const { fetch: send } = w;\n", "no-restricted-"],
    ["sendBeacon bound for later", "export const beacon = navigator.sendBeacon.bind(navigator);\n", "no-restricted-"],
  ])("%s is refused in a screen, a sign-in page and the mutation hook", async (_, source, rule) => {
    for (const filePath of [screen, signInPage, "src/api/useAppMutation.ts", "src/api/queryClient.ts"]) {
      const messages = await restrictions(filePath, source);
      // One spelling can be reported by two rules (the bare-global rule and the any-object rule): at least one, all of this kind.
      expect(messages.length, filePath).toBeGreaterThanOrEqual(1);
      expect(messages.length, filePath).toBeLessThanOrEqual(2);
      for (const message of messages) {
        expect(message).toContain(rule);
      }
    }
  }, slow);

  it("names that only look alike, and the handed client's methods, are not refused", async () => {
    const source = [
      'import type { QueryClient } from "@tanstack/react-query";',
      'import type { ApiClient } from "../api/client";',
      "export const load = (queryClient: QueryClient) => queryClient.fetchQuery({ queryKey: [\"test\"], queryFn: () => 1 });",
      "export const refetching = (query: { refetch: () => void; isFetching: boolean; fetchStatus: string }) => [query.refetch, query.isFetching, query.fetchStatus];",
      'export const save = (api: ApiClient) => api.POST("/api/account/logout");',
      'export const read = (api: ApiClient) => api.GET("/ops/tenants");',
      "",
    ].join("\n");
    expect(await restrictions(screen, source)).toEqual([]);
  }, slow);

  it("the client itself and tests may call fetch", async () => {
    const source = 'export const send = () => globalThis.fetch("/ops/tenants");\nexport const other = () => fetch("/ops/tenants");\n';
    expect(await restrictions("src/api/client.ts", source)).toEqual([]);
    expect(await restrictions("src/api/client.test.ts", source)).toEqual([]);
  }, slow);
});

describe("ESLint keeps the realtime connection in src/api/realtime.ts", () => {
  // The name is the plan's; since the review the realtime module has no exemption from the WebSocket ban either (it never names
  // WebSocket: the SignalR client it loads does), so of the two API modules only src/api/client.ts may name it.
  it("WebSocket_is_still_banned_outside_the_two_api_modules", async () => {
    const webSockets = [
      'export const open = () => new WebSocket("wss://other.example.test");\n',
      'export const open = () => new window.WebSocket("wss://other.example.test");\n',
      'export const open = () => new globalThis.WebSocket("wss://other.example.test");\n',
      'export const open = () => new self.WebSocket("wss://other.example.test");\n',
      'export const open = () => new window["WebSocket"]("wss://other.example.test");\n',
      "export const { WebSocket: Socket } = window;\n",
    ];
    const refusing = [screen, featureScreen, signInPage, "src/api/queryClient.ts", "src/api/useAppMutation.ts", "src/api/realtime.ts", "src/app/AuthProvider.tsx"];
    for (const source of webSockets) {
      for (const filePath of refusing) {
        const messages = await restrictions(filePath, source);
        expect(messages.length, `${filePath}: ${source}`).toBeGreaterThanOrEqual(1);
        expect(messages.length, `${filePath}: ${source}`).toBeLessThanOrEqual(2);
      }
      expect(await restrictions("src/api/client.ts", source), source).toEqual([]);
    }

    const signalR = [
      'import { HubConnectionBuilder } from "@microsoft/signalr";\nvoid HubConnectionBuilder;\n',
      'import * as signalR from "@microsoft/signalr";\nvoid signalR;\n',
      'import { HttpConnection } from "@microsoft/signalr/dist/esm/HttpConnection";\nvoid HttpConnection;\n',
      'export { HubConnectionBuilder } from "@microsoft/signalr";\n',
      'export const load = () => import("@microsoft/signalr");\n',
      // By its path inside node_modules.
      'import { HubConnectionBuilder } from "/node_modules/@microsoft/signalr";\nvoid HubConnectionBuilder;\n',
      'import { HubConnectionBuilder } from "node_modules/@microsoft/signalr/dist/esm/index.js";\nvoid HubConnectionBuilder;\n',
      'export const load = () => import("/node_modules/@microsoft/signalr/dist/esm/index.js");\n',
    ];
    const everywhereElse = [
      screen,
      featureScreen,
      signInPage,
      "src/features/admin/area/AdminShell.tsx",
      "src/features/admin/area/useAdminQuery.ts",
      "src/api/etag.ts",
      "src/api/client.ts",
      "src/api/useAppMutation.ts",
      "src/app/AuthProvider.tsx",
      "src/test/render.tsx",
    ];
    for (const source of signalR) {
      for (const filePath of everywhereElse) {
        const messages = await restrictions(filePath, source);
        expect(messages, `${filePath}: ${source}`).toHaveLength(1);
        expect(messages[0]).toMatch(/no-restricted-(imports|syntax).*src\/api\/realtime\.ts/);
      }
      expect(await restrictions("src/api/realtime.ts", source), source).toEqual([]);
    }
    // Static imports in tests too (the configuration test also checks every file); tests may write import() as they like.
    expect(await restrictions("src/app/Shell.test.tsx", signalR[0] ?? "")).toHaveLength(1);
  }, slow);

  it("the realtime test seam is for tests and test support only", async () => {
    const source = (path: string) => `import { setRealtimeDepsForTests } from "${path}";\nvoid setRealtimeDepsForTests;\n`;
    for (const [filePath, path] of [
      [screen, "../api/realtime"],
      [featureScreen, "../../api/realtime"],
      ["src/app/AuthProvider.tsx", "../api/realtime"],
      ["src/api/etag.ts", "./realtime"],
      ["src/api/etag.ts", "././realtime.ts"],
      ["src/features/admin/area/useAdminQuery.ts", "../../../api/realtime"],
    ] as const) {
      const messages = await restrictions(filePath, source(path));
      expect(messages, filePath).toHaveLength(1);
      expect(messages[0]).toContain("for tests only");
    }
    expect(await restrictions("src/test/fakeRealtime.ts", source("../api/realtime"))).toEqual([]);
    expect(await restrictions("src/app/Shell.test.tsx", source("../api/realtime"))).toEqual([]);
    // The rest of the module is for the app.
    expect(await restrictions(screen, 'import { createRealtime } from "../api/realtime";\nvoid createRealtime;\n')).toEqual([]);
  }, slow);
});
