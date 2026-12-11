import { http, HttpResponse } from "msw";
import { describe, expect, it, vi } from "vitest";
import { server } from "./server";
import { appSettled } from "./settled";

describe("appSettled", () => {
  it("Sees_a_follow_up_request_fired_two_timer_hops_after_an_answer", async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let started = false;
    let followUps = 0;
    server.use(
      http.get("/test/first", async () => {
        started = true;
        await gate;
        return HttpResponse.json({});
      }),
      http.get("/test/follow-up", () => {
        followUps += 1;
        return HttpResponse.json({});
      }),
    );
    // As an app would: the answer's handling schedules more work, which only then asks again.
    void fetch(new URL("/test/first", window.location.origin)).then(() => {
      setTimeout(() => {
        setTimeout(() => {
          void fetch(new URL("/test/follow-up", window.location.origin));
        }, 0);
      }, 0);
    });
    const settled = appSettled();
    // The first request is in flight while the helper polls; it is answered between two polls.
    await vi.waitFor(() => {
      expect(started).toBe(true);
    });
    release();
    await settled;
    expect(followUps).toBe(1);
  });

  it("Returns_when_nothing_is_asked", async () => {
    await appSettled();
  });
});
