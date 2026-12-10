// @vitest-environment node
import { describe, expect, it } from "vitest";
import { apiProxyOptions, serverPathPattern } from "./proxy";

describe("serverPathPattern", () => {
  // Vite tests a `^`-prefixed proxy key with `new RegExp(key).test(req.url)`, so this is exactly how the dev server matches.
  const proxied = (url: string) => new RegExp(serverPathPattern).test(url);

  it.each([
    "/u/abc",
    "/u",
    "/u?x=1",
    "/api",
    "/API/x",
    "/api%2Fx",
    "//api/x",
    "/openapi/v1.json",
    "/ops/tenants",
    "/intake/a",
    "/webhooks/a",
    "/health",
    "/hubs/x",
    "/Hubs#x",
    "/\\api/x",
  ])("proxies %s to the API", (url) => {
    expect(proxied(url)).toBe(true);
  });

  it.each(["/users", "/apiary", "/healthz", "/", "/dealers/u", "/signin", "/dealers/api"])("serves %s as the app", (url) => {
    expect(proxied(url)).toBe(false);
  });
});

describe("apiProxyOptions", () => {
  it.each(["https://localhost:52133", "https://127.0.0.1:52133", "https://[::1]:52133", "http://LOCALHOST:5000"])(
    "skips certificate checks only for the local development certificate: %s",
    (origin) => {
      expect(apiProxyOptions(origin)).toMatchObject({ target: origin, secure: false });
    },
  );

  it.each(["https://api.dealer.example", "https://10.0.0.5:443", "https://localhost.dealer.example"])(
    "verifies certificates for any other host: %s",
    (origin) => {
      expect(apiProxyOptions(origin)).toMatchObject({ target: origin, secure: true });
    },
  );

  it.each(["not a url", "", "localhost:52133", "ftp://localhost"])("rejects an unusable origin: %j", (origin) => {
    expect(() => apiProxyOptions(origin)).toThrow(/API origin/);
  });
});
