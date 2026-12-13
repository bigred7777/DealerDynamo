import { useQuery } from "@tanstack/react-query";
import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it, vi } from "vitest";
import { useEffect, useLayoutEffect, type ReactNode } from "react";
import { useLocation, useNavigate, type RouteObject } from "react-router";
import { api } from "../api/client";
import { toApiError } from "../api/problem";
import { startSecondStep } from "../features/auth/signInFlow";
import { fakeAccountServer, fakeEmail, fakeMe, fakeOperatorId, fakePassword, fakeTotp } from "../test/fakeAccount";
import { problemResponse } from "../test/handlers";
import { renderApp } from "../test/renderApp";
import { withRouteElement } from "../test/routeTable";
import { BackButton } from "../test/BackButton";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { PageHeader, useToast } from "../ui";
import { signOutTimeoutMs } from "./AuthProvider";
import { rememberReturnPath } from "./returnPath";
import { routes } from "./routes";
import type { AuthContextValue } from "./authContext";
import { useAuth } from "./useAuth";
import { usePageTitle } from "./usePageTitle";

/**
 * The app's routes with a plain page at /dealers in place of the dealer list, for tests whose own stand-in query reads
 * /ops/tenants beside the routes: the real list would read it too, and its rows are not the stand-in's.
 */
/** Stands in for the dealer list: its title only. */
function StandInDealersPage() {
  usePageTitle("Dealers");
  return <PageHeader title="Dealers" />;
}

const routesWithoutDealerList = withRouteElement(routes, "/dealers", <StandInDealersPage />);

function AuthReadout() {
  const auth = useAuth();
  return (
    <div>
      <p data-testid="auth-state">{auth.state}</p>
      <p data-testid="auth-who">{auth.operator?.email ?? auth.user?.displayName ?? ""}</p>
      <p data-testid="auth-reason">{auth.signedOutReason ?? ""}</p>
      <button type="button" onClick={() => void auth.signOut()}>
        Test sign out
      </button>
    </div>
  );
}

async function signInWithCode(email: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), email);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
  await user.click(screen.getByRole("button", { name: "Continue" }));
}

describe("AuthProvider", () => {
  it("decides staff from /ops/me", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(...fake.handlers);
    renderApp("/dealers", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    expect(screen.getByTestId("auth-who")).toHaveTextContent(fakeEmail.staff);
    expect(fake.requests.map((r) => r.path)).not.toContain("/api/me");
    expect(fakeOperatorId).toBeTruthy();
  });

  it("decides a dealership user from /api/me when /ops/me refuses", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    renderApp("/chat", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("dealerUser");
    });
    expect(screen.getByTestId("auth-who")).toHaveTextContent(fakeMe.displayName);
  });

  it("is signed out when both answer 401, and says when enrolment is pending", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    const first = renderApp("/sign-in", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("signedOut");
    });
    expect(first.location()).toBe("/sign-in");
    first.unmount();

    server.use(...fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" }).handlers);
    const second = renderApp("/", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-reason")).toHaveTextContent("enrollmentRequired");
    });
    expect(screen.getByTestId("auth-state")).toHaveTextContent("signedOut");
    await waitFor(() => {
      expect(second.location()).toBe("/account/authenticator");
    });
  });

  it("Expired_session_returns_to_the_same_page_after_sign_in", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(
      ...fake.handlers,
      http.get("/ops/tenants", () =>
        fake.state.session === "full"
          ? HttpResponse.json({ items: [], total: 0 })
          : problemResponse(401, "unauthenticated", "Sign-in required."),
      ),
    );
    const app = renderApp("/dealers?status=trial#list", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    app.queryClient.setQueryData(["tenants"], { items: ["test-cached-row"] });

    // The session ends on the server; the next request answers 401.
    fake.state.session = "none";
    await act(async () => {
      await api.GET("/ops/tenants");
    });

    // To sign-in, not an error page, with the cache cleared; the sign-in heading takes focus (this is not a fresh load).
    const signInHeading = await screen.findByRole("heading", { level: 1, name: "Sign in" });
    await waitFor(() => {
      expect(signInHeading).toHaveFocus();
    });
    expect(app.location()).toBe("/sign-in");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    expect(screen.getByText("Your session has ended. Sign in again to carry on where you were.")).toBeInTheDocument();
    // No live role as well as the description, so it is read once.
    expect(screen.queryByRole("status", { name: /session has ended/ })).not.toBeInTheDocument();
    expect(screen.getByText(/Your session has ended/).closest("[role=status],[role=alert],[aria-live]")).toBeNull();
    // Read with the heading, which has focus; and gone from the router state, so a reload would not show it again.
    expect(screen.getByRole("heading", { level: 1, name: "Sign in" })).toHaveAccessibleDescription(
      "Your session has ended. Sign in again to carry on where you were.",
    );
    await waitFor(() => {
      expect(app.locationState()).toBeNull();
    });
    expect(screen.getByText("Your session has ended. Sign in again to carry on where you were.")).toBeInTheDocument();

    await signInWithCode(fakeEmail.staff);
    await waitFor(() => {
      expect(app.location()).toBe("/dealers?status=trial#list");
    });
    expect(screen.getByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
  });

  it("the probes' own 401s on the sign-in page are not an expiry", async () => {
    const fake = fakeAccountServer({ kind: "staff" });
    server.use(...fake.handlers);
    const app = renderApp("/sign-in", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("signedOut");
    });
    expect(app.locations).toEqual(["/sign-in"]);
    expect(screen.queryByText(/Your session has ended/)).not.toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path === "/ops/me")).toHaveLength(1);
  });

  it.each(["//evil.example.com/steal", "/.//evil.example.com", "/a/..//evil.example.com", "/%73ign-in", "/api/account/logout"])(
    "Return_path_must_be_same_origin (%s)",
    async (pathname) => {
      server.use(...fakeAccountServer({ kind: "staff" }).handlers);
      rememberReturnPath({ pathname, search: "", hash: "" }, "staff");
      const app = renderApp("/sign-in");
      await signInWithCode(fakeEmail.staff);
      await waitFor(() => {
        expect(app.location()).toBe("/dealers");
      });
      expect(app.locations.some((l) => l.includes("evil") || l.startsWith("/api") || l.startsWith("/%73"))).toBe(false);
    },
  );

  it("a return path is kept for the same account, not for another person of the same kind", async () => {
    const first = fakeAccountServer({ kind: "dealerUser", session: "full", accountId: "test-user-a" });
    server.use(
      ...first.handlers,
      http.get("/ops/tenants", () => problemResponse(401, "unauthenticated", "Sign-in required.")),
    );
    const app = renderApp("/chat?view=test-a", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("dealerUser");
    });
    first.state.session = "none";
    await act(async () => {
      await api.GET("/ops/tenants");
    });
    await screen.findByRole("heading", { level: 1, name: "Sign in" });

    // Someone else signs in on the same page.
    server.use(...fakeAccountServer({ kind: "dealerUser", accountId: "test-user-b" }).handlers);
    await signInWithCode(fakeEmail.dealerUser);
    await waitFor(() => {
      expect(app.location()).toBe("/chat");
    });
  });

  it("the context value and the 401 handler stay the same across navigations", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const values = new Set<AuthContextValue>();
    function Recorder() {
      const auth = useAuth();
      const navigate = useNavigate();
      useEffect(() => {
        if (auth.state === "staff") values.add(auth);
      });
      return (
        <button type="button" onClick={() => void navigate("/dealers/new")}>
          Test go elsewhere
        </button>
      );
    }
    const app = renderApp("/dealers", <Recorder />);
    await waitFor(() => {
      expect(values.size).toBe(1);
    });
    await userEvent.setup().click(screen.getByRole("button", { name: "Test go elsewhere" }));
    await waitFor(() => {
      expect(app.location()).toBe("/dealers/new");
    });
    expect(values.size).toBe(1);
  });

  it("after sign-out a left-over second step cannot be resumed", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    function GoToSecondStep() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate("/sign-in/two-factor")}>
          Test open second step
        </button>
      );
    }
    const app = renderApp("/dealers", <><AuthReadout /><GoToSecondStep /></>);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    startSecondStep();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test sign out" }));
    await screen.findByRole("heading", { level: 1, name: "Sign in" });
    await user.click(screen.getByRole("button", { name: "Test open second step" }));
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
    expect(screen.getByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
  });

  it("a query that gets a 401 leads to sign-in with no error shown, then the page comes back with fresh data", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    let rows = ["test-row-1"];
    server.use(
      ...fake.handlers,
      http.get("/ops/tenants", () =>
        fake.state.session === "full"
          ? HttpResponse.json({ items: rows })
          : problemResponse(401, "unauthenticated", "Sign-in required."),
      ),
    );
    const errorsShown: string[] = [];
    function Tenants() {
      const query = useQuery({
        queryKey: ["tenants"],
        queryFn: async () => {
          const { data, error, response } = await api.GET("/ops/tenants");
          if (data === undefined || !response.ok) throw toApiError(response, error);
          return data as unknown as { items: string[] };
        },
      });
      if (query.isError) {
        errorsShown.push(query.error.message);
        return <p role="alert">Could not load dealers.</p>;
      }
      return <p>{query.data?.items.join(", ") ?? "Loading dealers"}</p>;
    }
    function OnDealers() {
      return useLocation().pathname === "/dealers" ? <Tenants /> : null;
    }
    const app = renderApp("/dealers", <OnDealers />, { routes: routesWithoutDealerList });
    expect(await screen.findByText("test-row-1")).toBeInTheDocument();

    fake.state.session = "none";
    rows = ["test-row-2"];
    await act(async () => {
      await app.queryClient.invalidateQueries({ queryKey: ["tenants"] });
    });
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();

    await signInWithCode(fakeEmail.staff);
    expect(await screen.findByText("test-row-2")).toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    expect(errorsShown).toEqual([]);
  });

  it("a return path is not carried across a change of role", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser" }).handlers);
    rememberReturnPath({ pathname: "/dealers/test-dealer", search: "", hash: "" }, "staff");
    const app = renderApp("/sign-in");
    await signInWithCode(fakeEmail.dealerUser);
    await waitFor(() => {
      expect(app.location()).toBe("/chat");
    });
  });

  it("Sign_out_clears_cached_data", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(...fake.handlers);
    const app = renderApp("/dealers", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    app.queryClient.setQueryData(["tenants"], { items: ["test-cached-row"] });
    app.queryClient.setQueryData(["tenant", "test-id"], { name: "Example Motors" });

    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test sign out" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
    expect(screen.getByTestId("auth-state")).toHaveTextContent("signedOut");
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    expect(fake.requests.some((r) => r.method === "POST" && r.path === "/api/account/logout")).toBe(true);
    // An explicit sign-out does not send the next person back to this page.
    expect(screen.queryByText(/Your session has ended/)).not.toBeInTheDocument();
  });

  it("A_sign_out_task_that_throws_at_once_does_not_hold_up_sign_out", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(...fake.handlers);
    let calls = 0;
    function Registers() {
      const auth = useAuth();
      useEffect(
        () =>
          auth.beforeSignOut(() => {
            calls += 1;
            throw new Error("Test task failed before it began");
          }),
        [auth],
      );
      return null;
    }
    renderApp("/dealers", <><AuthReadout /><Registers /></>);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });

    await userEvent.setup().click(screen.getByRole("button", { name: "Test sign out" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(calls).toBe(1);
    expect(fake.requests.some((r) => r.method === "POST" && r.path === "/api/account/logout")).toBe(true);
    expect(screen.getByTestId("auth-state")).toHaveTextContent("signedOut");
  });

  it("a sign-out that does not answer in 10 seconds is given up and says the server may not have finished", async () => {
    // Final review F-m5.
    server.use(
      http.post("/api/account/logout", () => new Promise<Response>(() => undefined)),
      ...fakeAccountServer({ kind: "staff", session: "full" }).handlers,
    );
    const app = renderApp("/dealers", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    try {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      await user.click(screen.getByRole("button", { name: "Test sign out" }));
      expect(app.location()).toBe("/dealers");
      await act(async () => {
        await vi.advanceTimersByTimeAsync(signOutTimeoutMs);
      });
      expect(await screen.findByRole("alert")).toHaveTextContent("Sign-out may not have finished on the server.");
      expect(app.location()).toBe("/sign-in");
    } finally {
      vi.useRealTimers();
    }
  });

  it("a failed sign-out still clears local state and says the server may not have finished", async () => {
    server.use(
      http.post("/api/account/logout", () => HttpResponse.error()),
      ...fakeAccountServer({ kind: "staff", session: "full" }).handlers,
    );
    const app = renderApp("/dealers", <AuthReadout />);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    app.queryClient.setQueryData(["tenants"], { items: ["test-cached-row"] });

    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test sign out" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Sign-out may not have finished on the server.");
    // The alert announces itself; it is not also the heading's description, so it is not read twice.
    expect(screen.getByRole("heading", { level: 1, name: "Sign in" })).not.toHaveAccessibleDescription(/Sign-out/);
    await waitFor(() => {
      expect(app.locationState()).toBeNull();
    });
    expect(app.location()).toBe("/sign-in");
    expect(screen.getByTestId("auth-state")).toHaveTextContent("signedOut");
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
  });
});

/** Rows a dealer-list stand-in shows, per signed-in account, so a test can tell one account's data from another's. */
interface TenantsServer {
  requests: number;
  rows: Record<string, string[]>;
}

/**
 * A real mounted query standing in for the dealer list, recording every set of rows it ever renders. `guarded`: as the page at
 * `/dealers` (inside `RequireStaff` and the shell). Otherwise beside the routes while the address is `/dealers`, so it stays mounted
 * until the navigation to sign-in lands: that checks the provider itself, without help from the guard unmounting the page early.
 */
function tenantsPage(seen: string[], guarded: boolean): { routes?: RouteObject[]; extra?: ReactNode } {
  function TenantsPage() {
    // Like a real page that shows who is signed in: it renders again whenever the auth state changes.
    const auth = useAuth();
    const query = useQuery({
      queryKey: ["tenants"],
      queryFn: async () => {
        const { data, error, response } = await api.GET("/ops/tenants");
        if (data === undefined || !response.ok) throw toApiError(response, error);
        return data as unknown as { items: string[] };
      },
    });
    const text = query.data?.items.join(", ") ?? "Loading dealers";
    seen.push(`${auth.state}: ${text}`);
    return guarded ? (
      <>
        <h1>Dealers</h1>
        <p>{text}</p>
      </>
    ) : (
      <p>{text}</p>
    );
  }
  function OnDealers() {
    return useLocation().pathname === "/dealers" ? <TenantsPage /> : null;
  }
  return guarded
    ? { routes: withRouteElement(routes, "/dealers", <TenantsPage />) }
    : { routes: routesWithoutDealerList, extra: <OnDealers /> };
}

/** /ops/tenants answering with the rows of whichever account the fake session belongs to, 401 without a session. */
function tenantsHandler(fake: { state: { session: string } }, account: () => string, server: TenantsServer) {
  return http.get("/ops/tenants", () => {
    server.requests += 1;
    return fake.state.session === "full"
      ? HttpResponse.json({ items: server.rows[account()] ?? [] })
      : problemResponse(401, "unauthenticated", "Sign-in required.");
  });
}

/** Lets every answer arrive and what it sets off settle (no request in flight, none new). */
async function settle() {
  await appSettled();
}

describe("AuthProvider: the cache when a session ends", () => {
  it.each([
    [204, "guarded page"],
    [500, "guarded page"],
    [204, "page outside a guard"],
    [500, "page outside a guard"],
  ] as const)(
    "sign-out (logout answers %i, %s) leaves the cache empty, refetches nothing, and the next account never sees the old rows",
    async (logoutStatus, placement) => {
      const first = fakeAccountServer({ kind: "staff", session: "full", accountId: "test-operator-a" });
      let account = "test-operator-a";
      const tenants: TenantsServer = { requests: 0, rows: { "test-operator-a": ["test-row-a"], "test-operator-b": ["test-row-b"] } };
      server.use(
        http.post("/api/account/logout", () => {
          if (logoutStatus !== 204) {
            // The server failed: its session is still valid.
            return problemResponse(500, "server-error", "Something went wrong.");
          }
          first.state.session = "none";
          return new HttpResponse(null, { status: 204 });
        }),
        tenantsHandler(first, () => account, tenants),
        ...first.handlers,
      );
      const seen: string[] = [];
      const page = tenantsPage(seen, placement === "guarded page");
      const app = renderApp("/dealers", page.extra, page.routes === undefined ? {} : { routes: page.routes });
      expect(await screen.findByText("test-row-a")).toBeInTheDocument();
      const before = tenants.requests;

      await userEvent.setup().click(screen.getByRole("button", { name: "Sign out" }));
      expect(await screen.findByLabelText(/^Email address/)).toBeInTheDocument();
      expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
      await settle();
      expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
      expect(tenants.requests).toBe(before);

      // Someone else signs in on the same browser.
      const seenBefore = seen.length;
      const second = fakeAccountServer({ kind: "staff", accountId: "test-operator-b" });
      account = "test-operator-b";
      server.use(tenantsHandler(second, () => account, tenants), ...second.handlers);
      await signInWithCode(fakeEmail.staff);
      expect(await screen.findByText("test-row-b")).toBeInTheDocument();
      expect(app.location()).toBe("/dealers");
      expect(seen.slice(seenBefore).some((text) => text.includes("test-row-a"))).toBe(false);
    },
  );

  it("session expiry leaves the cache empty, refetches nothing, and the next account never sees the old rows", async () => {
    const first = fakeAccountServer({ kind: "staff", session: "full", accountId: "test-operator-a" });
    let account = "test-operator-a";
    const tenants: TenantsServer = { requests: 0, rows: { "test-operator-a": ["test-row-a"], "test-operator-b": ["test-row-b"] } };
    server.use(tenantsHandler(first, () => account, tenants), ...first.handlers);
    const seen: string[] = [];
    const app = renderApp("/dealers", undefined, { routes: tenantsPage(seen, true).routes ?? routes });
    expect(await screen.findByText("test-row-a")).toBeInTheDocument();

    first.state.session = "none";
    const before = tenants.requests;
    await act(async () => {
      await app.queryClient.invalidateQueries({ queryKey: ["tenants"] });
    });
    expect(await screen.findByLabelText(/^Email address/)).toBeInTheDocument();
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    await settle();
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    // The one request that found the session gone, and nothing after it.
    expect(tenants.requests).toBe(before + 1);

    const seenBefore = seen.length;
    const second = fakeAccountServer({ kind: "staff", accountId: "test-operator-b" });
    account = "test-operator-b";
    server.use(tenantsHandler(second, () => account, tenants), ...second.handlers);
    await signInWithCode(fakeEmail.staff);
    expect(await screen.findByText("test-row-b")).toBeInTheDocument();
    expect(seen.slice(seenBefore).some((text) => text.includes("test-row-a"))).toBe(false);
  });
});

describe("AuthProvider: ending a session", () => {
  it("a navigation to sign-in that never arrives still ends on the sign-in page with an empty cache", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    let armed = true;
    // Something else navigates in the same moment (for example a page's own redirect), so the sign-in page never arrives.
    function Hijacker() {
      const auth = useAuth();
      const navigate = useNavigate();
      useLayoutEffect(() => {
        if (auth.endingSession === true && armed) {
          armed = false;
          void navigate("/dealers/new");
        }
      }, [auth.endingSession, navigate]);
      return null;
    }
    const app = renderApp("/dealers", <><AuthReadout /><Hijacker /></>);
    await waitFor(() => {
      expect(screen.getByTestId("auth-state")).toHaveTextContent("staff");
    });
    app.queryClient.setQueryData(["tenants"], { items: ["test-cached-row"] });
    await userEvent.setup().click(screen.getByRole("button", { name: "Sign out" }));
    await waitFor(() => {
      expect(armed).toBe(false);
    });
    expect(await screen.findByLabelText(/^Email address/, undefined, { timeout: 4000 })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    expect(screen.queryByRole("status", { name: "Loading" })).not.toBeInTheDocument();
  });

  it.each(["sign-out", "expiry"] as const)("toasts shown before the %s are gone on the sign-in page", async (how) => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(
      ...fake.handlers,
      // The dealer list at /dealers reads this too: an empty list while signed in, 401 once the session is gone.
      http.get("/ops/tenants", () =>
        fake.state.session === "full"
          ? HttpResponse.json({ total: 0, items: [] })
          : problemResponse(401, "unauthenticated", "Sign-in required."),
      ),
    );
    function Toaster() {
      const toast = useToast();
      return (
        <button type="button" onClick={() => { toast.show("Test limit saved."); }}>
          Test toast
        </button>
      );
    }
    renderApp("/dealers", <Toaster />);
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test toast" }));
    expect(screen.getByRole("region", { name: "Notifications" })).toBeInTheDocument();
    if (how === "sign-out") {
      await user.click(screen.getByRole("button", { name: "Sign out" }));
    } else {
      fake.state.session = "none";
      await act(async () => {
        await api.GET("/ops/tenants");
      });
    }
    await screen.findByLabelText(/^Email address/);
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    expect(screen.queryByText("Test limit saved.")).not.toBeInTheDocument();
  });

  it("after an explicit sign-out, going back to a staff page does not send the next person there", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full", accountId: "test-operator-a" }).handlers);
    const app = renderApp("/dealers/new", <BackButton />);
    await screen.findByRole("heading", { level: 1, name: "New dealer" });
    const user = userEvent.setup();
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await user.click(screen.getByRole("button", { name: "Sign out" }));
    await screen.findByLabelText(/^Email address/);

    // Back to the earlier staff page: the guard sends the visitor to sign-in again.
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.locations.filter((location) => location === "/dealers/new")).toHaveLength(2);
    });
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });

    server.use(...fakeAccountServer({ kind: "staff", accountId: "test-operator-b" }).handlers);
    await signInWithCode(fakeEmail.staff);
    await waitFor(() => {
      expect(app.location()).toBe("/dealers");
    });
  });
});
