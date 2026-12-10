import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { fakeAccountServer, fakeEmail } from "../../test/fakeAccount";
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";

describe("DealerUserPlaceholderPage", () => {
  it("Dealer_user_never_calls_ops_endpoints_after_the_role_check", async () => {
    const fake = fakeAccountServer({ kind: "dealerUser", session: "full" });
    const forbidden: string[] = [];
    server.use(
      ...fake.handlers,
      // Any /ops call other than the role probe fails the test.
      http.all("/ops/*", ({ request }) => {
        const path = new URL(request.url).pathname;
        if (path === "/ops/me") return undefined;
        forbidden.push(`${request.method} ${path}`);
        return HttpResponse.json({ problem: "test: this request must not be made" }, { status: 500 });
      }),
    );
    const app = renderApp("/");
    const heading = await screen.findByRole("heading", { level: 1, name: "Your DealerDynamo workspace is being set up" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
    expect(app.location()).toBe("/welcome");
    await waitFor(() => {
      expect(document.title).toBe("Your DealerDynamo workspace is being set up · DealerDynamo");
    });
    expect(screen.getByText(fakeEmail.dealerUser)).toBeInTheDocument();
    expect(screen.queryByRole("navigation", { name: "Main menu" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // Nothing cached for a dealership user.
    expect(app.queryClient.getQueryCache().getAll()).toHaveLength(0);
    app.unmount();

    // Staff pages send the person straight back, still with no /ops request.
    const second = renderApp("/dealers/new");
    await screen.findByRole("heading", { level: 1, name: "Your DealerDynamo workspace is being set up" });

    expect(forbidden).toEqual([]);
    expect(fake.requests.filter((r) => r.path === "/ops/me")).toHaveLength(2);
    expect(second.location()).toBe("/welcome");
    expect(second.queryClient.getQueryCache().getAll()).toHaveLength(0);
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
