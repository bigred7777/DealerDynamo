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

/** The API client module, however the relative path to it is written. */
const writeClientImport = {
  regex: "(^|/)api/client(\\.ts)?$",
  allowImportNames: ["readApi", "ApiClient", "ClientPaths"],
  message:
    "Screens read with readApi and write with the `api` that useAppMutation hands to the mutation function: (variables, { api }) => api.PUT(...). That client is bound to the session mutate() was called in.",
};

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
    // mutation that has waited, so screens cannot import it (or `apiForSession`) at all: they read with `readApi`, which has no
    // write methods. An import rule rather than a rule on `api.POST(...)` calls, because the handed client is also called `api`.
    files: ["src/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport], patterns: [writeClientImport] }],
    },
  },
  {
    // The files that may use the module-level `api`: the sign-in and account pages and sign-out (their writes are made at once,
    // outside any mutation), the client's own folder, and tests.
    files: ["src/features/auth/**/*.{ts,tsx}", "src/app/AuthProvider.tsx", "src/api/**/*.{ts,tsx}", "src/test/**/*.{ts,tsx}", "src/**/*.test.{ts,tsx}"],
    rules: {
      "no-restricted-imports": ["error", { paths: [useMutationImport] }],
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
