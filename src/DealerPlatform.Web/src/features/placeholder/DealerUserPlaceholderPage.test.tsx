import { useQuery } from "@tanstack/react-query";
import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { api } from "../../api/client";
import { fakeAccountServer, fakeEmail } from "../../test/fakeAccount";
import { renderApp } from "../../test/renderApp";
import { routes } from "../../app/routes";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { appSettled } from "../../test/settled";

/** Stands in for a staff page: asks for the dealer list the moment it mounts. */
function StaffFetchingPage() {
  const query = useQuery({
    queryKey: ["tenants"],
    queryFn: async () => {
      const { data, response } = await api.GET("/ops/tenants");
      return response.ok ? data : null;
    },
  });
  return (
    <>
      <h1>Staff dealer list</h1>
      <p>{query.isSuccess ? "Loaded" : "Loading"}</p>
    </>
  );
}

describe("DealerUserPlaceholderPage", () => {
  it("Dealer_user_never_calls_ops_endpoints_after_the_role_check", async () => {
    const fake = fakeAccountServer({ kind: "dealerUser", session: "full" });
    const forbidden: string[] = [];
    server.use(
      ...fake.handlers,
      // Any /ops call other than the role probe is recorded, and the test asserts there were none.
      http.all("/ops/*", ({ request }) => {
        const path = new URL(request.url).pathname;
        if (path === "/ops/me") return undefined;
        forbidden.push(`${request.method} ${path}`);
        return HttpResponse.json({ items: [] });
      }),
    );
    // A live trap: a stand-in staff page at /dealers that fetches /ops/tenants as soon as it mounts; then the app's own routes,
    // with the real dealer list there.
    const trap = withRouteElement(routes, "/dealers", <StaffFetchingPage />);
    const runs = [trap, routes].flatMap((table) => ["/", "/dealers"].map((start) => ({ table, start })));

    for (const { table, start } of runs) {
      const app = renderApp(start, undefined, { routes: table });
      await screen.findByRole("heading", { level: 1, name: "Your DealerDynamo workspace is being set up" });
      expect(app.location()).toBe("/welcome");
      // A fresh load (here through a redirect) leaves focus alone.
      expect(document.body).toHaveFocus();
      await waitFor(() => {
        expect(document.title).toBe("Your DealerDynamo workspace is being set up · DealerDynamo");
      });
      expect(screen.getByText(fakeEmail.dealerUser)).toBeInTheDocument();
      expect(screen.queryByRole("navigation", { name: "Main menu" })).not.toBeInTheDocument();
      expect(screen.queryByText("Staff dealer list")).not.toBeInTheDocument();
      expect(await axe(document.body)).toHaveNoViolations();
      await appSettled();
      // Nothing cached for a dealership user.
      expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
      app.unmount();
    }

    expect(forbidden).toEqual([]);
    expect(fake.requests.filter((r) => r.path === "/ops/me")).toHaveLength(4);
  });

  it("signs out", async () => {
    const fake = fakeAccountServer({ kind: "dealerUser", session: "full" });
    server.use(...fake.handlers);
    const app = renderApp("/welcome");
    await userEvent.setup().click(await screen.findByRole("button", { name: "Sign out" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(app.location()).toBe("/sign-in");
    expect(fake.requests.some((r) => r.method === "POST" && r.path === "/api/account/logout")).toBe(true);
  });

  it("sends staff to the dealer list and a signed-out visitor to sign-in", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    const staff = renderApp("/welcome");
    await waitFor(() => {
      expect(staff.location()).toBe("/dealers");
    });
    staff.unmount();

    server.use(...fakeAccountServer({ kind: "dealerUser" }).handlers);
    const visitor = renderApp("/welcome");
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    expect(visitor.location()).toBe("/sign-in");
  });
});
