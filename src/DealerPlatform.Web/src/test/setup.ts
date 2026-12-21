// First, as in main.tsx: Zod runs without compiling code, as it does in production under the CSP.
import "../app/zodCsp";
import "@testing-library/jest-dom/vitest";
import { cleanup } from "@testing-library/react";
import { afterAll, afterEach, beforeAll, beforeEach, expect, vi } from "vitest";
import * as axeMatchers from "vitest-axe/matchers";
import type { AxeMatchers } from "vitest-axe/matchers";
import { queryClient, resetUnauthorized } from "../api/queryClient";
import { clearReturnPath, resumeGuardedPaths } from "../app/returnPath";
import { endSecondStep } from "../features/auth/signInFlow";
import { resetViewAsState } from "../features/viewas/sessionStore";
import { resetChatRequests } from "./chatSilence";
import { FakeBroadcastChannel, resetFakeBroadcastChannels } from "./fakeBroadcastChannel";
import { installFakeRealtime, uninstallFakeRealtime } from "./fakeRealtime";
import { server, unhandledRequests } from "./server";
import { resetSettled } from "./settled";

expect.extend(axeMatchers);

// No test loads the SignalR client: the realtime connection is the fake installed below. Under Vitest the client would think it runs
// in Node and open a real socket that the mock API cannot see, so loading it fails instead.
vi.mock("@microsoft/signalr", () => {
  throw new Error("Tests use the fake realtime connection (src/test/fakeRealtime.ts), never the SignalR client.");
});

beforeEach(() => {
  installFakeRealtime();
  resetChatRequests();
});

// The API client needs a browser environment (it calls the page's own origin); the Node-environment tests under config/ never load it.
let resetAntiforgery: (() => void) | undefined;

/** "METHOD /path" of an unhandled request: never its query string, headers or body. */
function describeFrame(frame: { protocol: string; data: unknown }): string {
  const data = frame.data;
  const request = typeof data === "object" && data !== null && "request" in data ? data.request : undefined;
  if (request instanceof Request) {
    return `${request.method} ${new URL(request.url).pathname}`;
  }
  return `${frame.protocol} frame`;
}

beforeAll(async () => {
  if (typeof window !== "undefined") {
    ({ resetAntiforgery } = await import("../api/client"));
    // Tabs tell each other about session changes on a BroadcastChannel: tests get an in-memory one, reset after each test.
    vi.stubGlobal("BroadcastChannel", FakeBroadcastChannel);
  }
  // MSW 3 names the option onUnhandledFrame (MSW 2: onUnhandledRequest). This callback replaces MSW's own message (which prints the
  // request body) with method and path only, errors the request as the "error" strategy does, and records it, so the test fails
  // after it ends even when the code under test swallows the error.
  server.listen({
    onUnhandledFrame: ({ frame }) => {
      const request = describeFrame(frame);
      unhandledRequests.push(request);
      console.error(`[MSW] No mock handler for ${request}.`);
      throw new Error(`No mock handler for ${request}.`);
    },
  });
});

afterEach(async () => {
  cleanup();
  // After cleanup, which unmounts the app and so stops its connection: one still live fails the test, after the resets below. A
  // connect that was answered just before the unmount is stopped when its answer is taken, a few microtasks later: let those run.
  for (let i = 0; i < 5; i += 1) {
    await Promise.resolve();
  }
  let realtimeLeftOpen: Error | undefined;
  try {
    uninstallFakeRealtime();
  } catch (error) {
    realtimeLeftOpen = error instanceof Error ? error : new Error(String(error));
  }
  server.resetHandlers();
  resetSettled();
  // Module-level state must not carry from one test to the next, even when a test fails before its own clean-up.
  resetAntiforgery?.();
  resetUnauthorized();
  resetFakeBroadcastChannels();
  queryClient.clear();
  clearReturnPath();
  resumeGuardedPaths();
  endSecondStep();
  resetViewAsState();
  // The CRM area keeps the chosen store in this tab's session storage.
  if (typeof sessionStorage !== "undefined") sessionStorage.clear();
  if (unhandledRequests.length > 0) {
    const requests = unhandledRequests.splice(0).join(", ");
    throw new Error(`The test made requests no mock handler answered: ${requests}`);
  }
  if (realtimeLeftOpen !== undefined) {
    throw realtimeLeftOpen;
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
