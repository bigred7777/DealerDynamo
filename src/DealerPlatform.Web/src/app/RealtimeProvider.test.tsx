import { useQuery } from "@tanstack/react-query";
import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ChatNudges } from "../api/realtime";
import { fakeAccountServer, fakeEmail, fakePassword, fakeTotp } from "../test/fakeAccount";
import { fakeRealtime } from "../test/fakeRealtime";
import { renderApp } from "../test/renderApp";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { sessionChannelName } from "./AuthProvider";
import { useAuth } from "./useAuth";
import { useRealtimeEvent, useRealtimeState } from "./useRealtime";

const threadId = "00000000-0000-4000-8000-0000000000e1";
const tenantId = "00000000-0000-4000-8000-0000000000a1";

/** Shows the realtime state, records the nudges it hears, and offers sign-out. A new handler each render on purpose. */
function Probe({ heard }: { heard: unknown[] }) {
  const auth = useAuth();
  const state = useRealtimeState();
  useRealtimeEvent("message", (payload: ChatNudges["message"]) => {
    heard.push({ type: "message", ...payload });
  });
  useRealtimeEvent("support", (payload: ChatNudges["support"]) => {
    heard.push({ type: "support", ...payload });
  });
  return (
    <div>
      <p data-testid="auth-state">{auth.state}</p>
      <p data-testid="realtime-state">{state}</p>
      <button type="button" onClick={() => void auth.signOut()}>
        Test sign out
      </button>
      <button type="button" onClick={() => void auth.refresh()}>
        Test refresh
      </button>
    </div>
  );
}

/** A query beside the app (a chat query by default), counting its reads. */
function ChatQuery({ onRead, queryKey = ["chat", "test-thread"] }: { onRead: () => number; queryKey?: string[] }) {
  useQuery({
    queryKey,
    queryFn: onRead,
    staleTime: Infinity,
  });
  return null;
}

const realtimeState = () => screen.getByTestId("realtime-state");
const connected = async () => {
  await waitFor(() => {
    expect(realtimeState()).toHaveTextContent(/^connected$/);
  });
};

async function signInWithCode(email: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), email);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
  await user.click(screen.getByRole("button", { name: "Continue" }));
}

describe("RealtimeProvider", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("Starts_for_a_signed_in_user_and_stops_on_sign_out", async () => {
    const account = fakeAccountServer({ kind: "dealerUser", session: "full" });
    const openAtLogout: string[][] = [];
    server.use(
      // Answers nothing itself: it notes what was still connected when the logout request arrived, then the fake answers.
      http.post("/api/account/logout", () => {
        openAtLogout.push(fakeRealtime().openUrls());
      }),
      ...account.handlers,
    );
    const heard: unknown[] = [];
    const app = renderApp("/welcome", <Probe heard={heard} />);
    await connected();
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);

    await userEvent.setup().click(screen.getByRole("button", { name: "Test sign out" }));
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    // Stopped before the logout request was sent, not after its answer.
    expect(openAtLogout).toEqual([[]]);
    expect(fakeRealtime().openUrls()).toEqual([]);
    expect(fakeRealtime().stopCount()).toBe(1);
    expect(realtimeState()).toHaveTextContent(/^stopped$/);
    await act(async () => {
      await appSettled();
    });
    expect(fakeRealtime().starts).toHaveLength(1);
  });

  it("does not connect while signed out, loading or mid-enrolment", async () => {
    server.use(...fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" }).handlers);
    renderApp("/", <Probe heard={[]} />);
    expect(realtimeState()).toHaveTextContent(/^stopped$/);
    await act(async () => {
      await appSettled();
    });
    expect(fakeRealtime().starts).toEqual([]);
    expect(realtimeState()).toHaveTextContent(/^stopped$/);
  });

  it("Stops_when_another_tab_ends_the_session", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const app = renderApp("/dealers", <Probe heard={[]} />);
    await connected();
    await act(async () => {
      new BroadcastChannel(sessionChannelName).postMessage("ended");
      await appSettled();
    });
    expect(app.location()).toBe("/sign-in");
    expect(fakeRealtime().openUrls()).toEqual([]);
    expect(realtimeState()).toHaveTextContent(/^stopped$/);
  });

  it("stops when any request answers 401", async () => {
    const account = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...account.handlers);
    const app = renderApp("/welcome", <Probe heard={[]} />);
    await connected();
    account.state.session = "none";
    // The connection drops (the server closed it at the cookie's expiry); the reconnect is refused; the session check answers 401.
    act(() => {
      fakeRealtime().drop();
    });
    act(() => {
      fakeRealtime().retryNow();
    });
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(fakeRealtime().openUrls()).toEqual([]);
    expect(fakeRealtime().pendingRetries()).toBe(0);
  });

  it("Staff_and_dealership_users_connect_to_their_own_hub", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const staff = renderApp("/dealers", <Probe heard={[]} />);
    await connected();
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/staff"]);
    staff.unmount();
    expect(fakeRealtime().openUrls()).toEqual([]);

    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    renderApp("/welcome", <Probe heard={[]} />);
    await connected();
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    expect(fakeRealtime().starts.map((s) => s.url)).toEqual(["/hubs/staff", "/hubs/notifications"]);
  });

  it("delivers nudges to handlers without resubscribing on each render", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    const heard: unknown[] = [];
    renderApp("/welcome", <Probe heard={heard} />);
    await connected();
    act(() => {
      fakeRealtime().emit("message", { threadId, seq: 7 });
      fakeRealtime().emit("support", { tenantId, seq: 2 });
      fakeRealtime().emit("message", { threadId: "not-a-guid", seq: 8 });
    });
    expect(heard).toEqual([{ type: "message", threadId, seq: 7 }]);
  });

  it("Reconnect_makes_chat_queries_re_read", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    const reads = { count: 0 };
    const otherReads = { count: 0 };
    renderApp(
      "/welcome",
      <>
        <Probe heard={[]} />
        <ChatQuery onRead={() => (reads.count += 1)} />
        <ChatQuery queryKey={["chatter", "not-chat"]} onRead={() => (otherReads.count += 1)} />
      </>,
    );
    await connected();
    await waitFor(() => {
      expect(reads.count).toBe(2);
    });
    expect(otherReads.count).toBe(1);

    act(() => {
      fakeRealtime().drop();
    });
    expect(realtimeState()).toHaveTextContent(/^reconnecting$/);
    expect(reads.count).toBe(2);
    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    await connected();
    await waitFor(() => {
      expect(reads.count).toBe(3);
    });

    // And on every reconnect after that.
    act(() => {
      fakeRealtime().drop();
    });
    act(() => {
      fakeRealtime().restore();
      fakeRealtime().retryNow();
    });
    await connected();
    await waitFor(() => {
      expect(reads.count).toBe(4);
    });
    // Only the chat queries: nothing else is read again.
    await act(async () => {
      await appSettled();
    });
    expect(otherReads.count).toBe(1);
  });

  it("First_connect_also_makes_chat_queries_re_read", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    fakeRealtime().hold();
    const reads = { count: 0 };
    renderApp(
      "/welcome",
      <>
        <Probe heard={[]} />
        <ChatQuery onRead={() => (reads.count += 1)} />
      </>,
    );
    await waitFor(() => {
      expect(fakeRealtime().starts).toHaveLength(1);
    });
    expect(realtimeState()).toHaveTextContent(/^connecting$/);
    expect(reads.count).toBe(1);
    act(() => {
      fakeRealtime().release();
    });
    await connected();
    await waitFor(() => {
      expect(reads.count).toBe(2);
    });
  });

  it("A_refused_handshake_backs_off", async () => {
    const account = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...account.handlers);
    fakeRealtime().refuse();
    const app = renderApp("/welcome", <Probe heard={[]} />);
    await waitFor(() => {
      expect(realtimeState()).toHaveTextContent(/^reconnecting$/);
    });
    const checks = () => account.requests.filter((r) => r.path === "/api/me").length - 1;
    await waitFor(() => {
      expect(checks()).toBe(1);
    });

    for (let attempt = 2; attempt <= 6; attempt += 1) {
      // Nothing runs until the scheduled retry is due: no attempt or check in between.
      await act(async () => {
        await appSettled();
      });
      expect(fakeRealtime().starts).toHaveLength(attempt - 1);
      act(() => {
        fakeRealtime().retryNow();
      });
      await waitFor(() => {
        expect(checks()).toBe(attempt);
      });
    }
    expect(fakeRealtime().delays).toEqual([0, 2000, 5000, 10000, 30000, 30000]);
    expect(fakeRealtime().pendingRetries()).toBe(1);

    // The session has really ended: the next check answers 401 and the person goes to sign-in, with nothing left scheduled.
    account.state.session = "none";
    act(() => {
      fakeRealtime().retryNow();
    });
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(fakeRealtime().pendingRetries()).toBe(0);
    expect(realtimeState()).toHaveTextContent(/^stopped$/);
    expect(fakeRealtime().starts).toHaveLength(7);
  });

  it("A_new_session_never_hears_the_previous_sessions_connection", async () => {
    const dealer = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...dealer.handlers);
    const heard: unknown[] = [];
    const app = renderApp("/welcome", <Probe heard={heard} />);
    await connected();
    const previous = fakeRealtime().connections[0];
    expect(previous?.url).toBe("/hubs/notifications");

    await userEvent.setup().click(screen.getByRole("button", { name: "Test sign out" }));
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(previous?.live).toBe(false);

    // Another person signs in, in the same tab: staff this time.
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    await signInWithCode(fakeEmail.staff);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    await connected();
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/staff"]);
    expect(fakeRealtime().starts.map((s) => s.url)).toEqual(["/hubs/notifications", "/hubs/staff"]);

    // A late frame on the previous session's connection reaches nobody; the new connection is heard.
    act(() => {
      previous?.send("chat", "message", { threadId, seq: 9 });
      previous?.send("chat", "support", { tenantId, seq: 9 });
      previous?.send("closed-late");
    });
    expect(heard).toEqual([]);
    act(() => {
      fakeRealtime().emit("support", { tenantId, seq: 10 });
    });
    expect(heard).toEqual([{ type: "support", tenantId, seq: 10 }]);
  });

  it("A_connection_closed_at_once_backs_off_like_a_failed_attempt", async () => {
    const account = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...account.handlers);
    const reads = { count: 0 };
    renderApp(
      "/welcome",
      <>
        <Probe heard={[]} />
        <ChatQuery onRead={() => (reads.count += 1)} />
      </>,
    );
    const checks = () => account.requests.filter((r) => r.path === "/api/me").length - 1;
    // The server accepts each handshake and closes the connection at once (a re-check that fails after the handshake reply).
    for (let cycle = 1; cycle <= 6; cycle += 1) {
      await connected();
      act(() => {
        fakeRealtime().close();
      });
      await waitFor(() => {
        expect(checks()).toBe(cycle);
      });
      await act(async () => {
        await appSettled();
      });
      expect(fakeRealtime().starts).toHaveLength(cycle);
      act(() => {
        fakeRealtime().retryNow();
      });
    }
    expect(fakeRealtime().delays).toEqual([0, 2000, 5000, 10000, 30000, 30000]);
    await connected();
    // The chat queries were re-read on each connect, at the back-off's pace and no faster.
    await waitFor(() => {
      expect(reads.count).toBe(8);
    });
  });

  it("after sign-out a connect still on its way opens nothing", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    fakeRealtime().hold();
    const app = renderApp("/welcome", <Probe heard={[]} />);
    await waitFor(() => {
      expect(fakeRealtime().starts).toHaveLength(1);
    });
    await userEvent.setup().click(screen.getByRole("button", { name: "Test sign out" }));
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    act(() => {
      fakeRealtime().release();
    });
    await act(async () => {
      await appSettled();
    });
    expect(fakeRealtime().connections).toEqual([]);
    expect(fakeRealtime().pendingRetries()).toBe(0);
  });

  it("offline: no session check and no faster attempts; back online, the waiting retry runs at once", async () => {
    const account = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...account.handlers);
    const online = vi.spyOn(navigator, "onLine", "get").mockReturnValue(false);
    fakeRealtime().refuse();
    renderApp("/welcome", <Probe heard={[]} />);
    await waitFor(() => {
      expect(realtimeState()).toHaveTextContent(/^reconnecting$/);
    });
    for (let attempt = 2; attempt <= 4; attempt += 1) {
      act(() => {
        fakeRealtime().retryNow();
      });
      await act(async () => {
        await appSettled();
      });
      expect(fakeRealtime().starts).toHaveLength(attempt);
    }
    expect(fakeRealtime().delays).toEqual([0, 2000, 5000, 10000]);
    expect(account.requests.filter((r) => r.path === "/api/me")).toHaveLength(1);

    online.mockReturnValue(true);
    fakeRealtime().restore();
    act(() => {
      window.dispatchEvent(new Event("online"));
    });
    await connected();
    expect(fakeRealtime().starts).toHaveLength(5);
    expect(fakeRealtime().pendingRetries()).toBe(0);
  });

  it("a check that finds the same person signed in keeps the same connection", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    renderApp("/dealers", <Probe heard={[]} />);
    await connected();
    await userEvent.setup().click(screen.getByRole("button", { name: "Test refresh" }));
    await act(async () => {
      await appSettled();
    });
    expect(fakeRealtime().starts).toHaveLength(1);
    expect(fakeRealtime().stopCount()).toBe(0);
    expect(fakeRealtime().openUrls()).toEqual(["/hubs/staff"]);
  });
});
