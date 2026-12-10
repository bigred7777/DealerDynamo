/// <reference types="vitest/config" />
import { fileURLToPath } from "node:url";
import basicSsl from "@vitejs/plugin-basic-ssl";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";
import { apiProxyOptions, serverPathPattern } from "./config/proxy";

// The API origin the dev server proxies to, first set wins: API_HTTPS, then services__api__https__0 (both injected by the AppHost's
// reference to the `api` resource), then DP_API_ORIGIN (for running without Aspire), then the API's launch profile address.
const apiOrigin =
  process.env["API_HTTPS"] ??
  process.env["services__api__https__0"] ??
  process.env["DP_API_ORIGIN"] ??
  "https://localhost:52133";

// Tests run in one fixed time zone, whatever the machine's, so date tests mean the same everywhere. Set here, before anything reads a
// date, and passed to the test workers below; tests that need another zone pass dates computed for it rather than changing this.
const testTimeZone = "America/New_York";
if (process.env["VITEST"] !== undefined) {
  process.env["TZ"] = testTimeZone;
}

export default defineConfig({
  // HTTPS in development: the API's __Host- cookies are accepted only over HTTPS. The plugin makes a self-signed certificate under
  // node_modules/.vite at first start; no certificate or key is committed.
  plugins: [react(), basicSsl()],
  server: {
    strictPort: true,
    // Paths the server owns go to the API (same matching as the server's reserved prefixes); `vite preview` inherits this proxy.
    proxy: {
      [serverPathPattern]: apiProxyOptions(apiOrigin),
    },
  },
  build: {
    // The API serves the built app from its web root (git-ignored). It lies outside the Vite root, so emptying it must be explicit.
    outDir: fileURLToPath(new URL("../DealerPlatform.Api/wwwroot", import.meta.url)),
    emptyOutDir: true,
    // Never inline assets as data: URIs; the API's Content-Security-Policy allows data: for images only, and files are simpler to reason about.
    assetsInlineLimit: 0,
  },
  test: {
    environment: "jsdom",
    setupFiles: ["./src/test/setup.ts"],
    env: { TZ: testTimeZone },
    include: ["src/**/*.test.{ts,tsx}", "config/**/*.test.ts"],
    // Type-level tests: the files below are also checked by the TypeScript compiler as part of `npm test`.
    typecheck: {
      enabled: true,
      include: ["src/**/*.test.ts"],
      tsconfig: "./tsconfig.app.json",
    },
  },
});
