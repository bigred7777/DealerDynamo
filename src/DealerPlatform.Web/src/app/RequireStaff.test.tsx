import { useQuery } from "@tanstack/react-query";
import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { api } from "../api/client";
import { fakeAccountServer, fakeEmail, fakePassword, fakeTotp } from "../test/fakeAccount";
import { fakeDealer, tenantDetail } from "../test/fixtures/tenants";
import { fakeSettings } from "../test/fixtures/settings";
import { problemResponse } from "../test/handlers";
import { renderApp } from "../test/renderApp";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { withRouteElement } from "../test/routeTable";
import { rememberReturnPath, returnPathFor } from "./returnPath";
import { routes } from "./routes";

/** Stands in for a staff page: asks for the dealer list the moment it mounts. */
function StaffFetchingPage() {
  const query = useQuery({
    queryKey: ["tenants"],
    queryFn: async () => {
      const { data, response } = await api.GET("/ops/tenants");
      return response.ok ? data : null;
    },
  });
  return <h1>{query.isSuccess ? "Staff page loaded" : "Staff page"}</h1>;
}

const tenantId = "00000000-0000-4000-8000-0000000000d1";

async function signInWithCode(email: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText(/^Email address/), email);
  await user.type(screen.getByLabelText(/^Password/), fakePassword);
  await user.click(screen.getByRole("button", { name: "Sign in" }));
  await user.type(await screen.findByLabelText(/^Code/), fakeTotp);
  await user.click(screen.getByRole("button", { name: "Continue" }));
}

/**
 * Records every /ops request other than the role probe (answered with a 500 so the page gets nothing); the tests assert the list
 * is empty.
 */
function forbidOtherOpsRequests() {
  const calls: string[] = [];
  server.use(
    http.all("/ops/*", ({ request }) => {
      // The role probe goes on to the test's own handler.
      if (new URL(request.url).pathname === "/ops/me") return undefined;
      calls.push(`${request.method} ${new URL(request.url).pathname}`);
      return HttpResponse.json({ problem: "test: this request must not be made" }, { status: 500 });
    }),
  );
  return calls;
}

describe("RequireStaff", () => {
  it("shows a loading state while the role check runs, never the page and never a redirect", async () => {
    let release: () => void = () => undefined;
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(
      http.get("/ops/me", async () => {
        await new Promise<void>((resolve) => {
          release = resolve;
        });
        return HttpResponse.json({ accountId: "00000000-0000-4000-8000-000000000001", email: fakeEmail.staff });
      }),
      ...fake.handlers,
    );
    const app = renderApp("/dealers");
    expect(await screen.findByRole("status", { name: "Loading" })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(screen.queryByRole("navigation")).not.toBeInTheDocument();
    expect(app.locations).toEqual(["/dealers"]);
    expect(await axe(document.body)).toHaveNoViolations();
    release();
    expect(await screen.findByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
  });

  it("sends a dealership user from a staff page to the placeholder, with no other /ops request", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);
    const calls = forbidOtherOpsRequests();
    // A live trap: the staff page fetches /ops/tenants as soon as it mounts.
    const app = renderApp(`/dealers/${tenantId}/limits`, undefined, {
      routes: withRouteElement(routes, "/dealers/:tenantId/limits", <StaffFetchingPage />),
    });
    expect(await screen.findByRole("heading", { level: 1, name: "Your DealerDynamo workspace is being set up" })).toBeInTheDocument();
    expect(app.location()).toBe("/welcome");
    await appSettled();
    expect(calls).toEqual([]);
  });

  it("sends a signed-out visitor to sign-in and back to the page afterwards", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    server.use(...fakeDealer(tenantDetail({ id: tenantId, name: "Example Fictional Motors" })).handlers);
    server.use(...fakeSettings(tenantId).handlers); // the settings tab reads its settings and lead sources
    const app = renderApp(`/dealers/${tenantId}/settings?area=texting`);
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
    // Remembered for whichever staff account signs in, since nobody is known yet.
    expect(returnPathFor({ role: "staff", id: "test-any-operator" })).toBe(`/dealers/${tenantId}/settings?area=texting`);
    expect(returnPathFor({ role: "dealerUser", id: "test-any-user" })).toBeUndefined();
    await signInWithCode(fakeEmail.staff);
    await waitFor(() => {
      expect(app.location()).toBe(`/dealers/${tenantId}/settings?area=texting`);
    });
    expect(await screen.findByRole("heading", { level: 1, name: "Example Fictional Motors" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "Settings" })).toBeInTheDocument();
  });

  it("keeps the account a remembered path belongs to when the guard saves the same path", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    rememberReturnPath({ pathname: "/dealers", search: "?status=trial", hash: "" }, "staff", "test-operator-a");
    renderApp("/dealers?status=trial");
    await screen.findByRole("heading", { level: 1, name: "Sign in" });
    expect(returnPathFor({ role: "staff", id: "test-operator-a" })).toBe("/dealers?status=trial");
    expect(returnPathFor({ role: "staff", id: "test-operator-b" })).toBeUndefined();
  });

  it("sends a session that still needs an authenticator to enrolment", async () => {
    server.use(...fakeAccountServer({ kind: "staff", enrolled: false, session: "restricted" }).handlers);
    const app = renderApp("/dealers");
    await waitFor(() => {
      expect(app.location()).toBe("/account/authenticator");
    });
  });

  it("shows a plain access-denied page with sign out when the account may not use the console", async () => {
    const requests: string[] = [];
    server.use(
      http.get("/ops/me", () => {
        requests.push("/ops/me");
        return problemResponse(403, "forbidden", "Access denied.");
      }),
      http.get("/api/me", () => {
        requests.push("/api/me");
        return problemResponse(403, "tenant-access-denied", "Access denied.");
      }),
      http.post("/api/account/logout", () => new HttpResponse(null, { status: 204 })),
    );
    const calls = forbidOtherOpsRequests();
    const app = renderApp("/dealers");
    expect(await screen.findByRole("heading", { level: 1, name: "You cannot use this page" })).toBeInTheDocument();
    expect(screen.queryByLabelText(/^Email address/)).not.toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    expect(requests).toEqual(["/ops/me", "/api/me"]);
    expect(calls).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
    await userEvent.setup().click(screen.getByRole("button", { name: "Sign out" }));
    await waitFor(() => {
      expect(app.location()).toBe("/sign-in");
    });
  });

  it("shows an error with retry when the role check cannot reach the API, then the page once it can", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    let down = true;
    server.use(
      http.get("/ops/me", () => (down ? problemResponse(503, "unavailable", "Service unavailable.") : undefined)),
      ...fake.handlers,
    );
    const app = renderApp("/dealers");
    expect(await screen.findByRole("heading", { name: "DealerDynamo cannot be reached right now" })).toBeInTheDocument();
    expect(screen.queryByLabelText(/^Email address/)).not.toBeInTheDocument();
    expect(app.location()).toBe("/dealers");
    expect(await axe(document.body)).toHaveNoViolations();
    // A fresh load: focus is left alone.
    expect(document.body).toHaveFocus();
    down = false;
    await userEvent.setup().click(screen.getByRole("button", { name: "Try again" }));
    // Recovering counts as arriving on a new page: its heading takes focus.
    const heading = await screen.findByRole("heading", { level: 1, name: "Dealers" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });
});

describe("HomeRedirect", () => {
  it("shows access denied or the error with retry at the start page, not the sign-in form", async () => {
    server.use(
      http.get("/ops/me", () => problemResponse(403, "forbidden", "Access denied.")),
      http.get("/api/me", () => problemResponse(403, "tenant-access-denied", "Access denied.")),
    );
    const denied = renderApp("/");
    expect(await screen.findByRole("heading", { level: 1, name: "You cannot use this page" })).toBeInTheDocument();
    expect(denied.location()).toBe("/");
    denied.unmount();

    server.use(http.get("/ops/me", () => HttpResponse.error()));
    const down = renderApp("/");
    expect(await screen.findByRole("heading", { level: 1, name: "DealerDynamo cannot be reached right now" })).toBeInTheDocument();
    expect(screen.queryByLabelText(/^Email address/)).not.toBeInTheDocument();
    expect(down.location()).toBe("/");
  });
});

describe("NotFoundPage", () => {
  it("Unknown_path_shows_not_found", async () => {
    const fake = fakeAccountServer({ kind: "staff", session: "full" });
    server.use(...fake.handlers);
    const app = renderApp("/no-such-page");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    // Inside the shell for staff.
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(screen.getAllByRole("main")).toHaveLength(1);
    await waitFor(() => {
      expect(document.title).toBe("Page not found · DealerDynamo");
    });
    expect(screen.getByRole("link", { name: "Go to the start page" })).toHaveAttribute("href", "/");
    expect(app.location()).toBe("/no-such-page");
    expect(await axe(document.body)).toHaveNoViolations();
    app.unmount();

    // Under the staff section too.
    renderApp(`/dealers/${tenantId}/no-such-tab`);
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
  });

  it.each(["dealerUser", "signedOut"] as const)("is a bare page for anyone but staff (%s), with no /ops request", async (who) => {
    server.use(
      ...fakeAccountServer({ kind: who === "dealerUser" ? "dealerUser" : "staff", session: who === "dealerUser" ? "full" : "none" })
        .handlers,
    );
    const calls = forbidOtherOpsRequests();
    const app = renderApp("/no-such-page");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(screen.queryByRole("navigation", { name: "Main menu" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Sign out" })).not.toBeInTheDocument();
    expect(app.location()).toBe("/no-such-page");
    expect(calls).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("app routes never end in a segment with a dot", async () => {
    const { routes } = await import("./routes");
    const all: string[] = [];
    const visit = (list: typeof routes) => {
      for (const route of list) {
        if (route.path !== undefined) all.push(route.path);
        if (route.children !== undefined) visit(route.children);
      }
    };
    visit(routes);
    expect(all.length).toBeGreaterThan(10);
    for (const path of all) {
      expect(path.split("/").at(-1)).not.toContain(".");
    }
    const reserved = ["api", "ops", "openapi", "intake", "webhooks", "u", "health", "hubs"];
    for (const path of all) {
      expect(reserved).not.toContain(path.replace(/^\//, "").split("/")[0]);
    }
  });
});
