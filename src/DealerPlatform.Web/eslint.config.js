// @ts-check
import js from "@eslint/js";
import jsxA11y from "eslint-plugin-jsx-a11y";
import reactHooks from "eslint-plugin-react-hooks";
import reactRefresh from "eslint-plugin-react-refresh";
import globals from "globals";
import tseslint from "typescript-eslint";

const useMutationImport = {
  name: "@tanstack/react-query",
  importNames: ["useMutation"],
  message: "Use useAppMutation from src/api/useAppMutation: it keeps late results from an ended session away from callbacks.",
};

/** The API client module, however the path to it is written: ../api/client, ../api/./client, ../api//client, ../api/client.ts, ... */
const clientModule = "(^|/)api(/+\\.)*/+client(\\.[cm]?[jt]sx?)?$";
/** The same module as its own folder's files name it: ./client. */
const siblingClientModule = "^\\.(/+\\.)*/+client(\\.[cm]?[jt]sx?)?$";
/** A regex source as an esquery regex literal. */
const inSelector = (source) => source.replaceAll("/", "\\/");
const eitherClientModule = `(${inSelector(clientModule)})|(${inSelector(siblingClientModule)})`;

const writeClientMessage =
  "Screens read with readApi and write with the `api` that useAppMutation hands to the mutation function: (variables, { api }) => api.PUT(...). That client is bound to the session mutate() was called in.";

const writeClientImport = {
  regex: clientModule,
  allowImportNames: ["readApi", "ApiClient", "ClientPaths"],
  message: writeClientMessage,
};
const siblingClientImport = { ...writeClientImport, regex: siblingClientModule };

/** `clientForTests` is for test files, whatever else a file may import from the client. */
const testClientMessage = "clientForTests is for test files only.";
const testClientImports = [
  { regex: clientModule, importNames: ["clientForTests"], message: testClientMessage },
  { regex: siblingClientModule, importNames: ["clientForTests"], message: testClientMessage },
];

/**
 * The SignalR client opens the app's one realtime connection, in src/api/realtime.ts only (config/realtimeImports.test.ts checks the
 * same on the sources). Banned in every `no-restricted-imports` set below, tests included: they use the fake in src/test.
 */
const signalRMessage =
  "The realtime connection is made in src/api/realtime.ts only: screens use the hooks in src/app/useRealtime.ts, tests the fake in src/test/fakeRealtime.ts.";
/** The package by name, a file inside it, or either by its path inside node_modules. */
const signalRImport = { regex: "(^|/)@microsoft/signalr(/|$)", message: signalRMessage };

/** src/api/realtime, however the path to it is written (as `clientModule`), and from its own folder. */
const realtimeModule = "(^|/)api(/+\\.)*/+realtime(\\.[cm]?[jt]sx?)?$";
const siblingRealtimeModule = "^\\.(/+\\.)*/+realtime(\\.[cm]?[jt]sx?)?$";
/** The realtime module's test seam is for tests and test support. */
const realtimeTestImports = [realtimeModule, siblingRealtimeModule].map((regex) => ({
  regex,
  importNames: ["setRealtimeDepsForTests"],
  message: "setRealtimeDepsForTests is for tests only: test set-up installs the fake realtime connection.",
}));

/** Test support (src/test) is not for the app's own files. */
const testSupportImport = {
  regex: "^\\.{1,2}/(.*/)?test(/|$)",
  message: "src/test holds test support only: app files do not import it.",
};

/**
 * Ways of loading a module that name nothing, so they cannot be limited to the read-only client: import() of the client, import()
 * of anything that is not a plain string (a template, a variable), and Vite's import.meta.glob.
 */
const unnamedImports = [
  { selector: `ImportExpression[source.value=/${eitherClientModule}/]`, message: writeClientMessage },
  { selector: "ImportExpression[source.value=/(^|\\/)@microsoft\\/signalr(\\/|$)/]", message: signalRMessage },
  {
    selector: "ImportExpression:not([source.type='Literal'])",
    message: "import() takes a plain string here, so the rules on what a file may import can be checked.",
  },
  {
    selector: "MemberExpression[object.type='MetaProperty'][property.name=/^glob/]",
    message: "import.meta.glob is not used: it loads modules without naming what is imported.",
  },
];

/** In the files that may use `api`: passing it on to other files, under any name. */
const passOnMessage = "The API client is not passed on: only the files ESLint names may use `api`, and each imports it itself.";
const clientNames = "/^(api|apiForSession|clientForTests)$/";
const clientPassedOn = [
  { selector: `:matches(ExportNamedDeclaration, ExportAllDeclaration)[source.value=/${eitherClientModule}/]`, message: passOnMessage },
  { selector: `ExportNamedDeclaration[source=null] > ExportSpecifier[local.name=${clientNames}]`, message: passOnMessage },
  { selector: `ExportDefaultDeclaration[declaration.name=${clientNames}]`, message: passOnMessage },
  { selector: `ExportDefaultDeclaration[declaration.object.name=${clientNames}]`, message: passOnMessage },
  // import { api as client }, import * as client, import client: the rules below know the client by its own names only.
  ...["api", "apiForSession", "clientForTests"].map((name) => ({
    selector: `ImportDeclaration[source.value=/${eitherClientModule}/] > ImportSpecifier[imported.name='${name}']:not([local.name='${name}'])`,
    message: "Import the API client under its own name.",
  })),
  {
    selector: `ImportDeclaration[source.value=/${eitherClientModule}/] > :matches(ImportNamespaceSpecifier, ImportDefaultSpecifier)`,
    message: "Import the API client by name: import { api } from ...",
  },
  // const client = api; const post = api.POST; const { POST } = api: an alias could be exported under a name no rule knows.
  { selector: `VariableDeclarator[init.name=${clientNames}]`, message: passOnMessage },
  { selector: `VariableDeclarator[init.object.name=${clientNames}]`, message: passOnMessage },
  { selector: `AssignmentExpression[right.name=${clientNames}]`, message: passOnMessage },
];

const requestMessage = "Requests go through the API client only (src/api/client.ts), which binds every write to its session.";
const requestNames = "/^(fetch|XMLHttpRequest|sendBeacon|WebSocket|EventSource)$/";
const requestGlobals = ["fetch", "XMLHttpRequest", "EventSource", "WebSocket"].map((name) => ({ name, message: requestMessage }));
const requestProperties = [
  { object: "navigator", property: "sendBeacon", message: requestMessage },
  ...["window", "globalThis", "self"].flatMap((object) =>
    ["fetch", "XMLHttpRequest", "EventSource", "WebSocket"].map((property) => ({ object, property, message: requestMessage })),
  ),
];
/** The same names reached through any object (window.navigator.sendBeacon, w.fetch, x["fetch"]) or taken out by destructuring. */
const requestMembers = [
  { selector: `MemberExpression[computed=false][property.name=${requestNames}]`, message: requestMessage },
  { selector: `MemberExpression[computed=true][property.value=${requestNames}]`, message: requestMessage },
  { selector: `ObjectPattern > Property[key.name=${requestNames}]`, message: requestMessage },
];

/** The auth pages that import `api` today, each by name: a new file in that folder is a screen like any other until it is added. */
const authFilesUsingApi = [
  "AcceptInvitePage",
  "EnrollAuthenticatorPage",
  "ForgotPasswordPage",
  "RecoveryPage",
  "ResetPasswordPage",
  "SignInPage",
  "TwoFactorPage",
].map((name) => `src/features/auth/${name}.tsx`);

/** The dealer administration area's two request hooks: every other file under src/features/admin reads and writes through them. */
const adminRequestHooks = ["src/features/admin/area/useAdminQuery.ts", "src/features/admin/area/useAdminMutation.ts"];
const adminRequestMessage =
  "The dealer administration area reads with useAdminQuery and writes with useAdminMutation (src/features/admin/area): they add the impersonation headers only where the server allows them, key the cache per dealer and session, and drop late results.";
/** src/api/useAppMutation and src/api/impersonation, however the path to them is written (as `clientModule`). */
const useAppMutationModule = "(^|/)api(/+\\.)*/+useAppMutation(\\.[cm]?[jt]sx?)?$";
const impersonationModule = "(^|/)api(/+\\.)*/+impersonation(\\.[cm]?[jt]sx?)?$";
const adminScreenImports = {
  paths: [
    {
      name: "@tanstack/react-query",
      importNames: ["useMutation", "useQuery", "useQueries", "useSuspenseQuery", "useSuspenseQueries", "useInfiniteQuery", "useSuspenseInfiniteQuery"],
      message: adminRequestMessage,
    },
  ],
  patterns: [
    { regex: clientModule, message: adminRequestMessage },
    { regex: useAppMutationModule, message: adminRequestMessage },
    { regex: impersonationModule, message: adminRequestMessage },
    testSupportImport,
    signalRImport,
    ...realtimeTestImports,
  ],
};
/** In the area: import() of the modules above, which a plain-string import() would otherwise reach. */
const adminUnnamedImports = [useAppMutationModule, impersonationModule].map((source) => ({
  selector: `ImportExpression[source.value=/${inSelector(source)}/]`,
  message: adminRequestMessage,
}));
/**
 * Another feature's modules, from a file `depth` folders below src/features: the area may not use the staff console's request hooks
 * (`useDealer`, `useSettings`, ...). Allowed: the area itself, `src/features/shared/` (for pieces Tasks 7 and 8 extract to share),
 * and the pure modules the area is meant to reuse.
 */
const sharedFeatureModules = ["limits/limitCatalog", "limits/limitRows", "onboarding/stepCatalog", "settings/settingCatalog", "settings/settingRows"];
const otherFeatureMessage =
  "The dealer area does not use another feature's modules (they read and write as staff). Shared pieces live in src/features/shared/, or are one of the pure modules listed in eslint.config.js.";
const otherFeature = (depth) => ({
  regex: `^(\\.\\./){${String(depth)}}(?!admin(/|$)|shared(/|$)|(${sharedFeatureModules.join("|")})(\\.[cm]?[jt]sx?)?$)[^./]`,
  message: otherFeatureMessage,
});
/** From a file `depth` folders below src/features/crm: another feature's modules (anything but crm and shared). */
const crmOtherFeature = (depth) => ({
  regex: `^(\\.\\./){${String(depth)}}(?!crm(/|$)|shared(/|$))[^./]`,
  message: "The CRM area does not use another feature's modules. Shared pieces live in src/features/shared/; menu links between areas are slots the route table fills.",
});
const adminScreenImportsAt = (depth) => ({ ...adminScreenImports, patterns: [...adminScreenImports.patterns, otherFeature(depth)] });
/** Query and mutation defaults would reach the area's queries around the hooks: the area never sets them. */
const queryDefaults = "/^(setQueryDefaults|setMutationDefaults|setDefaultOptions)$/";
const noQueryDefaults = [
  { selector: `MemberExpression[computed=false][property.name=${queryDefaults}]`, message: adminRequestMessage },
  { selector: `MemberExpression[computed=true][property.value=${queryDefaults}]`, message: adminRequestMessage },
];

/** No real clock: the time comes from an injected `now`. */
const realClock = [
  { selector: "NewExpression[callee.name='Date'][arguments.length=0]", message: "Read the time from the injected `now` clock." },
  { selector: "CallExpression[callee.object.name='Date'][callee.property.name='now']", message: "Read the time from the injected `now` clock." },
  { selector: "CallExpression[callee.name='Date']", message: "Read the time from the injected `now` clock." },
];

export default tseslint.config(
  {
    // openapi/v1.json is a generated snapshot guarded by a server test, and src/api/schema.d.ts is generated from it: never lint either.
    ignores: ["openapi/**", "src/api/schema.d.ts", "dist/**", "playwright-report/**", "test-results/**", "blob-report/**"],
  },
  js.configs.recommended,
  tseslint.configs.strictTypeChecked,
  {
    languageOptions: {
      parserOptions: {
        projectService: true,
        tsconfigRootDir: import.meta.dirname,
      },
    },
  },
  {
    files: ["src/**/*.{ts,tsx}"],
    languageOptions: {
      globals: globals.browser,
    },
  },
  {
    // Hooks written as .ts files (useAuth.ts, usePageTitle.ts, useAppMutation.ts, ...) get the same rules as components.
    files: ["src/**/*.{ts,tsx}"],
    ...reactHooks.configs.flat["recommended-latest"],
  },
  {
    files: ["src/**/*.tsx"],
    ...reactRefresh.configs.vite,
  },
  {
    // WCAG 2.1 AA is the target: the strict accessibility rule set applies to every component.
    files: ["src/**/*.tsx"],
    ...jsxA11y.flatConfigs.strict,
  },
  {
    // Screens create mutations with useAppMutation (src/api/useAppMutation.ts), which keeps a result that answers after the
    // session ended away from every callback, and hands the mutation function the client to write with: one bound to the session
    // mutate() was called in. The module-level `api` reads the session only when a write is made, which is too late inside a
    // mutation that has waited, so screens cannot import it (or `apiForSession`) at all, statically or with import(): they read
    // with `readApi`, which has no write methods. An import rule rather than a rule on `api.POST(...)` calls, because the handed
    // client is also called `api`. Nothing sends a request by any other means either. These rules stop accidents and shortcuts;
    // the checks in src/api/client.ts are the guard.
    files: ["src/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport, testSupportImport, signalRImport, ...realtimeTestImports] }],
      "no-restricted-syntax": ["error", ...unnamedImports, ...requestMembers],
      "no-restricted-globals": ["error", ...requestGlobals],
      "no-restricted-properties": ["error", ...requestProperties],
    },
  },
  {
    // The contract limits pages work out what a change does from the time, and the onboarding wizard decides polling and "did not
    // finish" from it, and a view as the dealer counts its time left and stops at its end: they read it only from the injected clock
    // (`now`, or the view's `ViewAsClock`), so tests can fix it and nothing quietly depends on the real date. A page's default clock is
    // the one marked exception. Chat (src/features/chat) groups messages by day and labels times from the injected `now` too.
    // The UI primitives (src/ui) never read the clock at all: a date or time input is given its days by the page.
    files: [
      "src/features/limits/**/*.{ts,tsx}",
      "src/features/onboarding/**/*.{ts,tsx}",
      "src/features/viewas/**/*.{ts,tsx}",
      "src/features/chat/**/*.{ts,tsx}",
      "src/features/crm/**/*.{ts,tsx}",
      "src/ui/**/*.{ts,tsx}",
    ],
    rules: {
      "no-restricted-syntax": [
        "error",
        ...unnamedImports,
        ...requestMembers,
        ...realClock,
      ],
    },
  },
  {
    // The dealer administration area (Plan 7): no real clock either, as above. And the two impersonation headers may reach the key
    // write, the clear, /ops or the account endpoints only by mistake, so screens here cannot make a request any other way than
    // through useAdminQuery and useAdminMutation: not readApi, the client, useAppMutation, TanStack's own query and mutation hooks
    // or the header helpers. The two hooks are the exception, by name. config/adminAreaPaths.test.ts checks paths and header names.
    files: ["src/features/admin/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-syntax": ["error", ...unnamedImports, ...requestMembers, ...adminUnnamedImports, ...noQueryDefaults, ...realClock],
    },
  },
  // The CRM area (CRM daily work) imports only itself, src/features/shared, src/app, src/api and src/ui: another feature's modules are
  // refused at lint time too (config/featureImports.test.ts resolves every spelling). One block per folder depth, as for the admin area.
  ...[1, 2, 3].map((depth) => ({
    files: [`src/features/crm/${"*/".repeat(depth - 1)}*.{ts,tsx}`],
    rules: {
      "no-restricted-imports": [
        "error",
        { paths: [useMutationImport], patterns: [writeClientImport, testSupportImport, signalRImport, ...realtimeTestImports, crmOtherFeature(depth)] },
      ],
    },
  })),
  // One block per folder depth, because another feature is "../" from src/features/admin, "../../" from a folder in it, and so on.
  // config/adminAreaPaths.test.ts keeps the area's files within these depths.
  ...[1, 2, 3].map((depth) => ({
    files: [`src/features/admin/${"*/".repeat(depth - 1)}*.{ts,tsx}`],
    ignores: adminRequestHooks,
    rules: {
      "no-restricted-imports": ["error", adminScreenImportsAt(depth)],
    },
  })),
  {
    // The two hooks: the general screen rules (readApi allowed), and no other feature's modules either.
    files: adminRequestHooks,
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport, testSupportImport, otherFeature(2), signalRImport, ...realtimeTestImports] }],
    },
  },
  {
    // The client's own folder is no exception, apart from useAppMutation.ts below; there the module is "./client".
    files: ["src/api/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        { paths: [useMutationImport], patterns: [writeClientImport, siblingClientImport, testSupportImport, signalRImport, ...realtimeTestImports] },
      ],
    },
  },
  {
    // The realtime module: the one file that loads the SignalR client (with import(), so signed-out pages and tests never load it). It
    // has no exemption from the request rules: it never names WebSocket itself.
    files: ["src/api/realtime.ts"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport, siblingClientImport, testSupportImport] }],
      "no-restricted-syntax": [
        "error",
        ...unnamedImports.filter((rule) => rule.message !== signalRMessage),
        ...requestMembers,
      ],
    },
  },
  {
    // The files that may use the module-level `api`, each by name and for a reason: the sign-in and account pages and sign-out
    // make their writes at once, outside any mutation; useAppMutation makes the session's client. They may not pass it on.
    files: [...authFilesUsingApi, "src/app/AuthProvider.tsx", "src/api/useAppMutation.ts"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [testSupportImport, ...testClientImports, signalRImport, ...realtimeTestImports] }],
      "no-restricted-syntax": ["error", ...unnamedImports, ...requestMembers, ...clientPassedOn],
    },
  },
  {
    // The client itself: the one file that calls fetch.
    files: ["src/api/client.ts"],
    rules: {
      "no-restricted-syntax": ["error", ...unnamedImports],
      "no-restricted-globals": "off",
      "no-restricted-properties": "off",
    },
  },
  {
    // Test support: it may not hold or pass on the write-capable client either (a screen could not import it from here anyway).
    files: ["src/test/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport, signalRImport] }],
      "no-restricted-syntax": ["error", ...unnamedImports],
      "no-restricted-globals": "off",
      "no-restricted-properties": "off",
    },
  },
  {
    // Tests may load the client any way they like and call fetch.
    files: ["src/**/*.test.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [signalRImport] }],
      "no-restricted-syntax": "off",
      "no-restricted-globals": "off",
      "no-restricted-properties": "off",
    },
  },
  {
    // The test set-up loads the client with import() to reset its token between tests.
    files: ["src/test/setup.ts"],
    rules: {
      "no-restricted-syntax": "off",
    },
  },
  {
    files: ["*.{js,ts}", "config/**/*.ts", "e2e/**/*.ts", "scripts/**/*.{js,mjs}"],
    languageOptions: {
      globals: globals.node,
    },
  },
  {
    files: ["**/*.{js,mjs}"],
    ...tseslint.configs.disableTypeChecked,
  },
);
