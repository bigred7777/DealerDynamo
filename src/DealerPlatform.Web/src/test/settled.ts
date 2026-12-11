import { vi } from "vitest";
import { server } from "./server";

/** Requests the mock API has received and not yet finished answering, by MSW's request id. */
const inFlight = new Set<string>();
/** How many requests the mock API has received in this test. */
let received = 0;

server.events.on("request:start", ({ requestId }) => {
  inFlight.add(requestId);
  received += 1;
});
server.events.on("request:end", ({ requestId }) => {
  inFlight.delete(requestId);
});

/** For `setup.ts`, after each test: a request a test left held does not count in the next one. */
export function resetSettled(): void {
  inFlight.clear();
  received = 0;
}

/**
 * Waits until the app has settled: no request in flight and no new one received over two polls in a row, so what the last answers
 * did (renders, effects, navigation) has run and started nothing more. A positive signal for a test that then checks that nothing
 * else happened (no second request, no loop, no navigation), in place of a fixed wait. Fails after `timeout` when the app keeps
 * making requests (a loop).
 */
export async function appSettled({ timeout = 3000 }: { timeout?: number } = {}): Promise<void> {
  let seen = -1;
  await vi.waitFor(
    () => {
      const now = received;
      const quiet = inFlight.size === 0 && now === seen;
      seen = now;
      if (!quiet) throw new Error(`The app has not settled: ${String(inFlight.size)} request(s) in flight, ${String(now)} received.`);
    },
    { timeout, interval: 20 },
  );
}
