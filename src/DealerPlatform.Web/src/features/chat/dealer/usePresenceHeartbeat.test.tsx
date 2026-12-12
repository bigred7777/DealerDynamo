import { act, fireEvent, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { chatRequests } from "../../../test/chatSilence";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { dealerChat, me, renderDealerChat } from "../../../test/dealerChat";
import { problemResponse } from "../../../test/handlers";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";

let hidden = false;

function setHidden(next: boolean) {
  hidden = next;
  act(() => {
    document.dispatchEvent(new Event("visibilitychange"));
  });
}

beforeEach(() => {
  hidden = false;
  vi.spyOn(document, "visibilityState", "get").mockImplementation(() => (hidden ? "hidden" : "visible"));
});

afterEach(() => {
  vi.restoreAllMocks();
});

/** Every status request, with the fake time it reached the server at (sends are fire and forget: settle before reading). */
function recordSends(clock: { at(): number }) {
  const sends: { state: string; at: number }[] = [];
  server.use(
    http.put("/api/chat/presence", async ({ request }) => {
      const body = (await request.clone().json()) as { state: string };
      sends.push({ state: body.state, at: clock.at() });
      return undefined;
    }),
  );
  return sends;
}

describe("usePresenceHeartbeat", () => {
  it("Heartbeat_goes_away_after_five_idle_minutes_and_when_hidden", async () => {
    const rig = dealerChat();
    const { chat, clock } = rig;
    renderDealerChat("/chat", rig);
    await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    await appSettled();
    expect(chat.presenceCalls).toEqual(["active"]);

    // Every minute, the current state.
    clock.advance(60_000);
    await appSettled();
    expect(chat.presenceCalls).toEqual(["active", "active"]);

    // Five minutes without input from the start: away, at the five-minute mark (not at the next minute).
    clock.advance(239_999);
    await appSettled();
    expect(chat.presenceCalls.filter((s) => s === "away")).toEqual([]);
    clock.advance(1);
    await appSettled();
    expect(chat.presenceCalls.at(-1)).toBe("away");
    const afterIdle = chat.presenceCalls.length;

    // Input again: active at once (the last send was long enough ago).
    clock.advance(15_000);
    fireEvent.keyDown(window, { key: "a" });
    await appSettled();
    expect(chat.presenceCalls.slice(afterIdle)).toEqual(["active"]);

    // Hidden: away, but not within ten seconds of the last send; when the gap ends.
    setHidden(true);
    await appSettled();
    expect(chat.presenceCalls.slice(afterIdle)).toEqual(["active"]);
    clock.advance(10_000);
    await appSettled();
    expect(chat.presenceCalls.slice(afterIdle)).toEqual(["active", "away"]);

    // Ten flips inside one gap: nothing at once, one send of the latest state when it ends, and nothing if that is what was sent.
    for (let i = 0; i < 10; i += 1) setHidden(i % 2 === 0 ? false : true);
    await appSettled();
    expect(chat.presenceCalls.slice(afterIdle)).toEqual(["active", "away"]);
    clock.advance(10_000);
    await appSettled();
    expect(chat.presenceCalls.slice(afterIdle)).toEqual(["active", "away"]);
    setHidden(false);
    await appSettled();
    expect(chat.presenceCalls.slice(afterIdle)).toEqual(["active", "away", "active"]);
  });

  it("Status_sends_are_never_closer_than_ten_seconds_and_stay_far_below_the_limit", async () => {
    const rig = dealerChat();
    const sends = recordSends(rig.clock);
    renderDealerChat("/chat", rig);
    await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    await appSettled();
    // Ten minutes of a tab flipped every second and input every few seconds.
    for (let second = 1; second <= 600; second += 1) {
      rig.clock.advance(1_000);
      setHidden(second % 2 === 0);
      if (second % 3 === 0) fireEvent.pointerDown(window);
      if (second % 10 === 0) await appSettled();
    }
    await appSettled();
    const gaps = sends.slice(1).map((send, i) => send.at - (sends[i]?.at ?? 0));
    expect(Math.min(...gaps)).toBeGreaterThanOrEqual(10_000);
    // At most seven a minute (six changes and a tick), so two tabs stay under the server's 30.
    for (let start = rig.clock.at() - 600_000; start < rig.clock.at(); start += 1_000) {
      expect(sends.filter((s) => s.at >= start && s.at < start + 60_000).length).toBeLessThanOrEqual(7);
    }
    expect(rig.chat.presenceCalls.length).toBeLessThanOrEqual(70);
  });

  it("The_heartbeat_stops_when_the_areas_are_left", async () => {
    const rig = dealerChat();
    renderDealerChat("/chat", rig);
    await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    await appSettled();
    expect(rig.chat.presenceCalls).toEqual(["active"]);
    expect(rig.clock.everyCount(60_000)).toBeGreaterThan(0);

    // The dealership is suspended meanwhile: the access-denied page replaces both areas.
    rig.account.state.refused = true;
    server.use(http.all("/api/chat/*", () => problemResponse(403, "tenant-access-denied", "Access denied.")));
    act(() => {
      fakeRealtime().emit("presence", { userId: me });
    });
    expect(await screen.findByRole("heading", { level: 1, name: "You cannot use this page" })).toBeInTheDocument();
    await appSettled();
    const puts = () => chatRequests().filter((r) => r === "PUT /api/chat/presence").length;
    const sent = puts();
    // No timer is left, and neither time, input nor the tab changing sends anything.
    expect(rig.clock.everyCount(60_000)).toBe(0);
    rig.clock.advance(600_000);
    fireEvent.keyDown(window, { key: "a" });
    setHidden(true);
    setHidden(false);
    rig.clock.advance(60_000);
    await appSettled();
    expect(puts()).toBe(sent);
  });

  it("A_429_pauses_status_sends_until_Retry_After", async () => {
    const rig = dealerChat();
    let refuse = true;
    server.use(
      http.put("/api/chat/presence", () =>
        refuse ? problemResponse(429, "rate-limited", "Too many status updates.", {}, { "Retry-After": "120" }) : undefined,
      ),
    );
    const sends = recordSends(rig.clock);
    renderDealerChat("/chat", rig);
    await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    await appSettled();
    expect(sends).toHaveLength(1);
    refuse = false;
    // The minute's tick falls inside the two minutes asked for: not sent.
    rig.clock.advance(60_000);
    await appSettled();
    expect(sends).toHaveLength(1);
    rig.clock.advance(60_000);
    await appSettled();
    expect(sends).toHaveLength(2);
    // Nothing was shown for it.
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("Sign_out_clears_status_and_stops_the_connection", async () => {
    const rig = dealerChat();
    const app = renderDealerChat("/chat", rig);
    await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    await vi.waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    await appSettled();
    const cleared = rig.chat.hold("DELETE", "/api/chat/presence");

    await userEvent.setup().click(screen.getByRole("button", { name: "Sign out" }));
    await cleared.arrived;
    // The connection is already stopped and the logout not yet sent: the status is cleared while the session still exists.
    expect(fakeRealtime().openUrls()).toEqual([]);
    expect(rig.account.requests.some((r) => r.path === "/api/account/logout")).toBe(false);
    cleared.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
    expect(rig.chat.presenceCalls.at(-1)).toBe("cleared");
    expect(rig.account.requests.some((r) => r.path === "/api/account/logout")).toBe(true);
    // Nothing after the clear: the heartbeat stopped first.
    rig.clock.advance(120_000);
    await appSettled();
    expect(rig.chat.presenceCalls.at(-1)).toBe("cleared");
  });

  it("A_slow_status_clear_never_holds_up_sign_out_for_more_than_two_seconds", async () => {
    const rig = dealerChat();
    renderDealerChat("/chat", rig);
    await screen.findByRole("heading", { level: 1, name: "Colleagues" });
    await appSettled();
    const held = rig.chat.hold("DELETE", "/api/chat/presence");
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      fireEvent.click(screen.getByRole("button", { name: "Sign out" }));
      await held.arrived;
      await act(async () => {
        await vi.advanceTimersByTimeAsync(1_999);
      });
      expect(rig.account.requests.some((r) => r.path === "/api/account/logout")).toBe(false);
      await act(async () => {
        await vi.advanceTimersByTimeAsync(1);
      });
    } finally {
      vi.useRealTimers();
    }
    await vi.waitFor(() => {
      expect(rig.account.requests.some((r) => r.path === "/api/account/logout")).toBe(true);
    });
    held.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
  });
});
