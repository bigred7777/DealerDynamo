// @ts-check
import js from "@eslint/js";
import jsxA11y from "eslint-plugin-jsx-a11y";
import reactHooks from "eslint-plugin-react-hooks";
import reactRefresh from "eslint-plugin-react-refresh";
import globals from "globals";
import tseslint from "typescript-eslint";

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
    // session ended away from every callback.
    files: ["src/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          paths: [
            {
              name: "@tanstack/react-query",
              importNames: ["useMutation"],
              message: "Use useAppMutation from src/api/useAppMutation: it keeps late results from an ended session away from callbacks.",
            },
          ],
        },
      ],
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
