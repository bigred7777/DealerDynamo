/// <reference types="vitest/config" />
import { fileURLToPath } from "node:url";
import basicSsl from "@vitejs/plugin-basic-ssl";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

// The API origin the dev server proxies to. Under Aspire the AppHost's reference to the `api` resource injects API_HTTPS (and the
// equivalent .NET service-discovery variable); without Aspire, set DP_API_ORIGIN. The last fallback is the API's launch profile.
const apiOrigin =
  process.env["API_HTTPS"] ??
  process.env["services__api__https__0"] ??
  process.env["DP_API_ORIGIN"] ??
  "https://localhost:52133";

// Paths the server owns, matched by first path segment only (so /api and /api/x are proxied, /apiary is not).
const serverPrefixes = ["api", "ops", "openapi", "intake", "webhooks", "u", "health", "hubs"];

const proxyToApi = {
  target: apiOrigin,
  // The API's local certificate is a development certificate; nothing else is proxied by this dev-only server.
  secure: false,
  // Keep the browser's Host, so the API sees the dev server's origin and its __Host- cookies bind to it.
  changeOrigin: false,
  ws: true,
};

export default defineConfig({
  // HTTPS in development: the API's __Host- cookies are accepted only over HTTPS. The plugin makes a self-signed certificate under
  // node_modules/.vite at first start; no certificate or key is committed.
  plugins: [react(), basicSsl()],
  server: {
    strictPort: true,
    proxy: {
      [`^/(${serverPrefixes.join("|")})(?:[/?#]|$)`]: proxyToApi,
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
    include: ["src/**/*.test.{ts,tsx}"],
    // Type-level tests: the files below are also checked by the TypeScript compiler as part of `npm test`.
    typecheck: {
      enabled: true,
      include: ["src/**/*.test.ts"],
      tsconfig: "./tsconfig.json",
    },
  },
});
