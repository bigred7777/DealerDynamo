import "@testing-library/jest-dom/vitest";
import { cleanup } from "@testing-library/react";
import { afterAll, afterEach, beforeAll, expect } from "vitest";
import * as axeMatchers from "vitest-axe/matchers";
import type { AxeMatchers } from "vitest-axe/matchers";
import { server, unhandledRequests } from "./server";

expect.extend(axeMatchers);

// The API client needs a browser environment (it calls the page's own origin); the Node-environment tests under config/ never load it.
let resetAntiforgery: (() => void) | undefined;

beforeAll(async () => {
  if (typeof window !== "undefined") {
    ({ resetAntiforgery } = await import("../api/client"));
  }
  // MSW 3 names the option onUnhandledFrame (MSW 2: onUnhandledRequest). The callback keeps the "error" behaviour (the request
  // errors and MSW prints why) and also records the request, so the test fails even when the code under test swallows the error.
  server.listen({
    onUnhandledFrame: ({ frame, defaults }) => {
      const data: unknown = frame.data;
      const request = typeof data === "object" && data !== null && "request" in data ? data.request : undefined;
      unhandledRequests.push(request instanceof Request ? `${request.method} ${request.url}` : `${frame.protocol} frame`);
      defaults.error();
      throw new Error("No mock handler for this request.");
    },
  });
});

afterEach(() => {
  cleanup();
  server.resetHandlers();
  resetAntiforgery?.();
  if (unhandledRequests.length > 0) {
    const requests = unhandledRequests.splice(0).join(", ");
    throw new Error(`The test made requests no mock handler answered: ${requests}`);
  }
});

afterAll(() => {
  server.close();
});

// vitest-axe ships its matcher types for an older Vitest global namespace; declare them on the current `vitest` module instead.
declare module "vitest" {
  // Type parameters must match Vitest's own declaration for the interfaces to merge.
  // eslint-disable-next-line @typescript-eslint/no-empty-object-type, @typescript-eslint/no-unused-vars
  interface Assertion<R, T> extends AxeMatchers {}
  // eslint-disable-next-line @typescript-eslint/no-empty-object-type
  interface AsymmetricMatchersContaining extends AxeMatchers {}
}
