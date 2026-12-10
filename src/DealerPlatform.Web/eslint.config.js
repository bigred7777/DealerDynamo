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

/** The API client module, however the path to it is written: ../api/client, ../api/./client, ../api/client.ts, .js, ... */
const clientModule = "(^|/)api/(\\./)*client(\\.[cm]?[jt]sx?)?$";
const writeClientMessage =
  "Screens read with readApi and write with the `api` that useAppMutation hands to the mutation function: (variables, { api }) => api.PUT(...). That client is bound to the session mutate() was called in.";

const writeClientImport = {
  regex: clientModule,
  allowImportNames: ["readApi", "ApiClient", "ClientPaths"],
  message: writeClientMessage,
};

/** The same module as its own folder's files name it: ./client. */
const siblingClientModule = "^\\./(\\./)*client(\\.[cm]?[jt]sx?)?$";
const siblingClientImport = { ...writeClientImport, regex: siblingClientModule };

/** Test support (src/test) is not for the app's own files. */
const testSupportImport = {
  regex: "^\\.{1,2}/(.*/)?test(/|$)",
  message: "src/test holds test support only: app files do not import it.",
};

/** import("…/api/client"): a dynamic import names nothing, so it cannot be limited to the read-only client. */
const dynamicClientImport = {
  selector: `ImportExpression[source.value=/${clientModule.replaceAll("/", "\\/")}/]`,
  message: writeClientMessage,
};

const dynamicSiblingClientImport = {
  selector: `ImportExpression[source.value=/${siblingClientModule.replaceAll("/", "\\/")}/]`,
  message: writeClientMessage,
};

/** In the files that may use `api`: passing it on to other files. */
const clientReExports = [
  {
    selector: `:matches(ExportNamedDeclaration, ExportAllDeclaration)[source.value=/(${clientModule.replaceAll("/", "\\/")})|(${siblingClientModule.replaceAll("/", "\\/")})/]`,
    message: "The API client is not re-exported: only the files ESLint names may use `api`.",
  },
  {
    selector: "ExportNamedDeclaration[source=null] > ExportSpecifier[local.name=/^(api|apiForSession|clientForTests)$/]",
    message: "The API client is not re-exported: only the files ESLint names may use `api`.",
  },
];

const requestMessage = "Requests go through the API client only (src/api/client.ts), which binds every write to its session.";
const requestGlobals = [
  { name: "fetch", message: requestMessage },
  { name: "XMLHttpRequest", message: requestMessage },
  { name: "EventSource", message: requestMessage },
  { name: "WebSocket", message: requestMessage },
];
const requestProperties = [
  { object: "navigator", property: "sendBeacon", message: requestMessage },
  ...["window", "globalThis", "self"].flatMap((object) =>
    ["fetch", "XMLHttpRequest"].map((property) => ({ object, property, message: requestMessage })),
  ),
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
    // client is also called `api`. Nothing sends a request by any other means either.
    files: ["src/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport, testSupportImport] }],
      "no-restricted-syntax": ["error", dynamicClientImport],
      "no-restricted-globals": ["error", ...requestGlobals],
      "no-restricted-properties": ["error", ...requestProperties],
    },
  },
  {
    // The client's own folder is no exception, apart from the two files named below; there the module is "./client".
    files: ["src/api/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport, siblingClientImport, testSupportImport] }],
      "no-restricted-syntax": ["error", dynamicClientImport, dynamicSiblingClientImport],
    },
  },
  {
    // The files that may use the module-level `api`, each for a reason: the sign-in and account pages and sign-out make their
    // writes at once, outside any mutation; useAppMutation makes the session's client. They may not pass the client on.
    files: ["src/features/auth/**/*.{ts,tsx}", "src/app/AuthProvider.tsx", "src/api/useAppMutation.ts"],
    ignores: ["**/*.test.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [testSupportImport] }],
      "no-restricted-syntax": ["error", dynamicClientImport, dynamicSiblingClientImport, ...clientReExports],
    },
  },
  {
    // The client itself: the one file that calls fetch.
    files: ["src/api/client.ts"],
    rules: {
      "no-restricted-globals": "off",
      "no-restricted-properties": "off",
    },
  },
  {
    // Test support: it may not hold or pass on the write-capable client either (a screen could not import it from here anyway).
    files: ["src/test/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport] }],
      "no-restricted-globals": "off",
      "no-restricted-properties": "off",
    },
  },
  {
    files: ["src/**/*.test.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport] }],
      "no-restricted-globals": "off",
      "no-restricted-properties": "off",
    },
  },
  {
    // Tests may load the client any way they like; the test set-up loads it with import() to reset its token between tests.
    files: ["src/**/*.test.{ts,tsx}", "src/test/setup.ts"],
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
