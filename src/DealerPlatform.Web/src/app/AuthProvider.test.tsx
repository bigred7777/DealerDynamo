import { useQuery } from "@tanstack/react-query";
import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { useEffect } from "react";
import { useLocation, useNavigate } from "react-router";
import { api } from "../api/client";
import { toApiError } from "../api/problem";
import { startSecondStep } from "../features/auth/signInFlow";
import { fakeAccountServer, fakeEmail, fakeMe, fakeOperatorId, fakePassword, fakeTotp } from "../test/fakeAccount";
import { problemResponse } from "../test/handlers";
import { renderApp } from "../test/renderApp";
import { server } from "../test/server";
import { rememberReturnPath } from "./returnPath";
import type { AuthContextValue } from "./authContext";
import { useAuth } from "./useAuth";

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
    renderApp("/welcome", <AuthReadout />);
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

    // To sign-in, not an error page, with the cache cleared.
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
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
    const app = renderApp("/welcome?view=test-a", <AuthReadout />);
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
      expect(app.location()).toBe("/welcome");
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
        <button type="button" onClick={() => void navigate("/welcome")}>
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
      expect(app.location()).toBe("/welcome");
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
    const app = renderApp("/dealers", <OnDealers />);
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
      expect(app.location()).toBe("/welcome");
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
