// @vitest-environment node
import { describe, expect, it } from "vitest";
import { localTarget } from "./e2eTarget";

describe("the end-to-end suite's target", () => {
  it.each(["https://localhost:44325", "https://127.0.0.1:52133", "https://[::1]:5173", "https://LOCALHOST:5173"])("runs against %s", (value) => {
    expect(localTarget(value, "DP_E2E_BASE_URL", {})).toBe(value);
  });

  it.each(["https://staging.example.com", "https://10.0.0.5:443", "https://localhost.example.org"])("refuses %s", (value) => {
    expect(() => localTarget(value, "DP_E2E_BASE_URL", {})).toThrow(/DP_E2E_BASE_URL points at .*not this machine.*DP_E2E_ALLOW_REMOTE=1/);
  });

  it("runs against another host only with the override", () => {
    expect(localTarget("https://staging.example.com", "DP_E2E_BASE_URL", { DP_E2E_ALLOW_REMOTE: "1" })).toBe("https://staging.example.com");
    expect(() => localTarget("https://staging.example.com", "DP_E2E_BASE_URL", { DP_E2E_ALLOW_REMOTE: "true" })).toThrow();
  });

  it("refuses a value that is not a URL", () => {
    expect(() => localTarget("localhost:5173", "DP_E2E_PRODUCTION_URL", {})).toThrow(/DP_E2E_PRODUCTION_URL/);
  });
});
