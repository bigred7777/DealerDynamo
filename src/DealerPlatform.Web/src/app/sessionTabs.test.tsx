import { act, waitFor, within, type BoundFunctions, type queries } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { describe, expect, it } from "vitest";
import { api } from "../api/client";
import { currentSessionGeneration, SessionEndedError } from "../api/queryClient";
import { fakeAccountServer, fakeEmail, fakePassword, fakeRecoveryCodes, fakeTotp } from "../test/fakeAccount";
import { postedMessages } from "../test/fakeBroadcastChannel";
import { problemResponse } from "../test/handlers";
import { renderApp, type RenderAppResult } from "../test/renderApp";
import { withRouteElement } from "../test/routeTable";
import { server } from "../test/server";
import { sessionChannelName } from "./AuthProvider";
import { routes } from "./routes";
import { useAuth } from "./useAuth";

type View = BoundFunctions<typeof queries>;

const tenantId = "00000000-0000-4000-8000-000000000001";
const endedNotice = "Your session has ended. Sign in again to carry on where you were.";

function Readout() {
  const auth = useAuth();
  return (
    <div>
      <p data-testid="auth-state">{auth.state}</p>
      <button type="button" onClick={() => void auth.signOut()}>
        Test sign out
      </button>
    </div>
  );
}

/** One tab: the app with its own provider, router and query client. Tabs share the browser: the server fake and the channel. */
function openTab(route: string): RenderAppResult & { view: View } {
  const tab = renderApp(route, <Readout />, { routes: withRouteElement(routes, "/dealers", <h1>Test dealers page</h1>) });
  const view: View = within(tab.container);
  return { ...tab, view };
}

async function shows(tab: { view: View }, state: string) {
  await waitFor(() => {
    expect(tab.view.getByTestId("auth-state")).toHaveTextContent(state);
  });
}

/** Lets every message posted so far arrive, and what it sets off settle. */
async function settle() {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 50));
  });
}

/** Another tab, as far as the channel can tell: something that only posts. */
function otherTab() {
  return new BroadcastChannel(sessionChannelName);
}

const messages = () => postedMessages.map((message) => message.data);

describe("tabs tell each other when the session changes", () => {
  it("signing out in one tab ends the session in the other, and only one message is sent", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const first = openTab("/dealers");
    const second = openTab("/dealers");
    await shows(first, "staff");
    await shows(second, "staff");
    const before = currentSessionGeneration();

    await userEvent.setup().click(first.view.getByRole("button", { name: "Test sign out" }));

    // The other tab is taken to sign-in exactly as after an expiry.
    await waitFor(() => {
      expect(second.location()).toBe("/sign-in");
    });
    expect(await second.view.findByText(endedNotice)).toBeInTheDocument();
    await shows(second, "signedOut");
    // The tab that signed out did not hear itself: no session-ended notice there.
    await waitFor(() => {
      expect(first.location()).toBe("/sign-in");
    });
    expect(first.view.queryByText(endedNotice)).not.toBeInTheDocument();
    await settle();
    // One message, a bare word; the tab that heard it said nothing back.
    expect(postedMessages).toEqual([{ name: "dp-session", data: "ended" }]);
    expect(currentSessionGeneration()).toBeGreaterThan(before);
  });

  it("a session that expires in one tab ends the other, with one message", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(...fake.handlers);
    const first = openTab("/dealers");
    const second = openTab("/dealers");
    await shows(first, "staff");
    await shows(second, "staff");

    // The session expires; one tab's request is answered 401. (The 401 handler is the app's one handler, registered by the tab
    // that opened last.)
    fake.state.session = "none";
    await act(async () => {
      await api.GET("/ops/me");
    });

    for (const tab of [first, second]) {
      await waitFor(() => {
        expect(tab.location()).toBe("/sign-in");
      });
      expect(await tab.view.findByText(endedNotice)).toBeInTheDocument();
    }
    await settle();
    expect(messages()).toEqual(["ended"]);
  });

  it("signing in in one tab ends the session of a tab signed in as someone else", async () => {
    // The first tab was opened while nobody was signed in and still shows the sign-in form.
    server.use(...fakeAccountServer({ kind: "staff", accountId: "test-operator-a" }).handlers);
    const first = openTab("/sign-in");
    await first.view.findByLabelText(/^Email address/);
    // Since then someone signed in; the second tab is theirs.
    server.use(...fakeAccountServer({ kind: "staff", session: "full", accountId: "test-operator-b" }).handlers);
    const second = openTab("/dealers");
    await shows(second, "staff");
    expect(messages()).toEqual([]);

    // Now another person signs in on the first tab: the browser's cookies become theirs.
    server.use(...fakeAccountServer({ kind: "staff", accountId: "test-operator-a" }).handlers);
    const user = userEvent.setup();
    await user.type(first.view.getByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(first.view.getByLabelText(/^Password/), fakePassword);
    await user.click(first.view.getByRole("button", { name: "Sign in" }));
    // The password alone starts no session: nothing is said yet.
    await user.type(await first.view.findByLabelText(/^Code/), fakeTotp);
    expect(messages()).toEqual([]);
    await user.click(first.view.getByRole("button", { name: "Continue" }));

    await shows(first, "staff");
    await waitFor(() => {
      expect(second.location()).toBe("/sign-in");
    });
    expect(await second.view.findByText(endedNotice)).toBeInTheDocument();
    await shows(second, "signedOut");
    await settle();
    expect(postedMessages).toEqual([{ name: "dp-session", data: "started" }]);
    // The tab that signed in is not disturbed by anything the other did.
    expect(first.view.getByTestId("auth-state")).toHaveTextContent("staff");
  });

  it.each(["ended", "started"] as const)("a write waiting in a tab that hears \"%s\" is never replayed", async (message) => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    let attempts = 0;
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.post("/ops/tenants/:tenantId/status", async () => {
        attempts += 1;
        await held;
        // What the API answers once the cookies are someone else's: the token no longer matches.
        return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
      }),
    );
    const tab = openTab("/dealers");
    await shows(tab, "staff");
    const write = api
      .POST("/ops/tenants/{tenantId}/status", { params: { path: { tenantId } }, body: { status: "Active", reason: "" } })
      .catch((e: unknown) => e);
    await waitFor(() => {
      expect(attempts).toBe(1);
    });

    otherTab().postMessage(message);
    await waitFor(() => {
      expect(tab.location()).toBe("/sign-in");
    });
    release();

    expect(await write).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(1);
    await settle();
    // Only the other tab's message: this one answered nothing.
    expect(messages()).toEqual([message]);
  });

  it("a signed-out tab on the sign-in page that hears \"started\" checks who is signed in instead of keeping a stale form", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    const tab = openTab("/sign-in");
    await tab.view.findByLabelText(/^Email address/);
    const before = currentSessionGeneration();

    // Someone signs in in another tab.
    fake.state.session = "full";
    otherTab().postMessage("started");

    await shows(tab, "staff");
    expect(await tab.view.findByRole("heading", { name: "Test dealers page" })).toBeInTheDocument();
    await settle();
    expect(messages()).toEqual(["started"]);
    // A write that was waiting here while signed out does not go out under the new session.
    expect(currentSessionGeneration()).toBe(before + 1);
  });

  it("a signed-out tab that hears \"ended\" stays as it is", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    const tab = openTab("/sign-in");
    await tab.view.findByLabelText(/^Email address/);
    const before = currentSessionGeneration();
    const probes = fake.requests.length;

    otherTab().postMessage("ended");
    await settle();

    expect(tab.location()).toBe("/sign-in");
    expect(tab.view.queryByText(endedNotice)).not.toBeInTheDocument();
    expect(fake.requests).toHaveLength(probes);
    expect(currentSessionGeneration()).toBe(before);
    expect(messages()).toEqual(["ended"]);
  });

  it("a tab waiting for the sign-in code that hears \"started\" goes back to sign-in", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    const tab = openTab("/sign-in");
    const user = userEvent.setup();
    await user.type(await tab.view.findByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(tab.view.getByLabelText(/^Password/), fakePassword);
    await user.click(tab.view.getByRole("button", { name: "Sign in" }));
    await tab.view.findByLabelText(/^Code/);

    otherTab().postMessage("started");

    await waitFor(() => {
      expect(tab.location()).toBe("/sign-in");
    });
    expect(await tab.view.findByText(endedNotice)).toBeInTheDocument();
    await settle();
    expect(messages()).toEqual(["started"]);
  });

  describe.each(["ended", "started"] as const)("a tab setting up its authenticator app right after signing in that hears \"%s\"", (message) => {
    /** Signs in with a password on an account with no authenticator: the app goes straight to the enrolment page. */
    async function reachSetup() {
      const fake = fakeAccountServer({ kind: "staff", enrolled: false });
      server.use(...fake.handlers);
      const tab = openTab("/sign-in");
      const user = userEvent.setup();
      await user.type(await tab.view.findByLabelText(/^Email address/), fakeEmail.staff);
      await user.type(tab.view.getByLabelText(/^Password/), fakePassword);
      await user.click(tab.view.getByRole("button", { name: "Sign in" }));
      expect(await tab.view.findByText(/^otpauth:/)).toBeInTheDocument();
      expect(tab.view.getByText("TEST KEYT ESTK EYTE STKE Y234")).toBeInTheDocument();
      return { fake, tab, user };
    }

    async function expectEnded(tab: Awaited<ReturnType<typeof reachSetup>>["tab"]) {
      await waitFor(() => {
        expect(tab.location()).toBe("/sign-in");
      });
      expect(await tab.view.findByText(endedNotice)).toBeInTheDocument();
      await settle();
      // It stays there: no role check turns it into whoever is signed in now, and nothing sends it back to enrolment.
      expect(tab.location()).toBe("/sign-in");
      expect(tab.view.getByTestId("auth-state")).toHaveTextContent("signedOut");
      // The setup key and the recovery codes are gone from the page and from the cache.
      expect(tab.view.queryByText(/otpauth:/)).not.toBeInTheDocument();
      expect(tab.view.queryByText(/TEST KEYT/)).not.toBeInTheDocument();
      expect(tab.view.queryByText(/TEST\d-CODE\d/)).not.toBeInTheDocument();
      expect(document.body.textContent).not.toContain("TESTKEY");
      expect(tab.queryClient.getQueryCache().getAll()).toEqual([]);
    }

    it("at the setup key: goes to sign-in, and the key is gone", async () => {
      const { fake, tab } = await reachSetup();
      const said = messages().length;

      // In the other tab someone signed out, or signed in: either way the cookies are no longer this person's.
      fake.state.session = message === "started" ? "full" : "none";
      fake.state.enrolled = message === "started";
      otherTab().postMessage(message);

      await expectEnded(tab);
      // This tab said "started" once when it signed in, and nothing since.
      expect(messages().slice(0, said)).toEqual(["started"]);
      expect(messages().slice(said)).toEqual([message]);
    });

    it("at the recovery codes: goes to sign-in, and the codes are gone", async () => {
      const { fake, tab, user } = await reachSetup();
      await user.type(tab.view.getByLabelText(/^Code/), fakeTotp);
      await user.click(tab.view.getByRole("button", { name: "Check code" }));
      expect(await tab.view.findByText(fakeRecoveryCodes[0] ?? "")).toBeInTheDocument();

      if (message === "ended") fake.state.session = "none";
      otherTab().postMessage(message);

      await expectEnded(tab);
    });
  });

  it("anything else on the channel is ignored", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const tab = openTab("/dealers");
    await shows(tab, "staff");
    const before = currentSessionGeneration();

    const other = otherTab();
    other.postMessage({ kind: "ended" });
    other.postMessage("test-unknown-word");
    other.postMessage(null);
    await settle();

    expect(tab.view.getByTestId("auth-state")).toHaveTextContent("staff");
    expect(tab.location()).toBe("/dealers");
    expect(currentSessionGeneration()).toBe(before);
  });
});

describe("a sign-in starts a new session for writes", () => {
  it("a write that began while signed out is not replayed under the session a sign-in starts", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    let attempts = 0;
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.post("/api/account/password/forgot", async () => {
        attempts += 1;
        await held;
        return problemResponse(400, "antiforgery-invalid", "The antiforgery token is missing or invalid.");
      }),
    );
    const tab = openTab("/sign-in");
    await tab.view.findByLabelText(/^Email address/);
    const before = currentSessionGeneration();
    const write = api.POST("/api/account/password/forgot", { body: { email: "nobody@example.com" } }).catch((e: unknown) => e);
    await waitFor(() => {
      expect(attempts).toBe(1);
    });

    const user = userEvent.setup();
    await user.type(tab.view.getByLabelText(/^Email address/), fakeEmail.staff);
    await user.type(tab.view.getByLabelText(/^Password/), fakePassword);
    await user.click(tab.view.getByRole("button", { name: "Sign in" }));
    await user.type(await tab.view.findByLabelText(/^Code/), fakeTotp);
    // The password step alone starts no session.
    expect(currentSessionGeneration()).toBe(before);
    await user.click(tab.view.getByRole("button", { name: "Continue" }));
    await shows(tab, "staff");
    expect(currentSessionGeneration()).toBe(before + 1);
    release();

    expect(await write).toBeInstanceOf(SessionEndedError);
    expect(attempts).toBe(1);
  });
});
