import { vi } from "vitest";
import { server } from "./server";

/** Requests the mock API has received and not yet finished answering, by MSW's request id. */
const inFlight = new Set<string>();
/** How many requests the mock API has received in this test. */
let received = 0;
/** How many it has finished answering. */
let answered = 0;

server.events.on("request:start", ({ request, requestId }) => {
  inFlight.add(requestId);
  received += 1;
  // A request the app cancelled (its page was left) gets no "request:end": it counts as answered when it is aborted.
  request.signal.addEventListener("abort", () => {
    if (inFlight.delete(requestId)) answered += 1;
  });
});
server.events.on("request:end", ({ requestId }) => {
  if (inFlight.delete(requestId)) answered += 1;
});

/** For `setup.ts`, after each test: a request a test left held does not count in the next one. */
export function resetSettled(): void {
  inFlight.clear();
  received = 0;
  answered = 0;
}

/**
 * Waits until the app has settled: nothing in flight, and neither a new request nor a new answer across two consecutive polls (so at
 * least two poll intervals after the last answer), which gives what that answer set off (renders, effects, timers, navigation) the time to
 * start any follow-up request, and that request would be seen. A positive signal for a test that then checks that nothing else happened
 * (no second request, no loop, no navigation), in place of a fixed wait. Fails after `timeout` when the app keeps making requests (a loop).
 */
export async function appSettled({ timeout = 3000 }: { timeout?: number } = {}): Promise<void> {
  let quietPolls = 0;
  let seen = "";
  await vi.waitFor(
    () => {
      const now = `${String(received)}/${String(answered)}`;
      quietPolls = inFlight.size === 0 && now === seen ? quietPolls + 1 : 0;
      seen = now;
      if (quietPolls < 2) throw new Error(`The app has not settled: ${String(inFlight.size)} request(s) in flight, ${now} received/answered.`);
    },
    { timeout, interval: 20 },
  );
}
