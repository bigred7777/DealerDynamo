import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, type HttpHandler } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../app/paths";
import { RequireDealerAdmin } from "../../app/RequireStaff";
import { routes } from "../../app/routes";
import { fakeAccountServer, fakeMe } from "../../test/fakeAccount";
import { fakeAdminServer, type FakeAdminOptions } from "../../test/fixtures/admin";
import { fakeRooftopId } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { AdminShell } from "./area/AdminShell";
import { DealerAdminProvider } from "./area/DealerAdminProvider";

const tenantId = fakeMe.tenantId;
const dealerName = "Example Fictional Motors Group";
const twoStores = [
  { rooftopId: fakeRooftopId(1), name: "Example Motors North" },
  { rooftopId: fakeRooftopId(2), name: "Example Motors South" },
];

/** The overview as a signed-in administrator sees it, with "today" fixed (local time; tests run in New York). */
function openOverview(today: Date, data: Omit<FakeAdminOptions, "tenantId">, before: HttpHandler[] = []) {
  server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
  server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", name: dealerName, ...data }).handlers);
  // Handlers that answer before the fake (they may fall through to it).
  server.use(...before);
  const table = withRouteElement(
    routes,
    paths.admin.overview,
    <RequireDealerAdmin>
      <DealerAdminProvider>
        <AdminShell today={today} />
      </DealerAdminProvider>
    </RequireDealerAdmin>,
  );
  return renderApp(paths.admin.overview, undefined, { routes: table });
}

function channelItem(name: string): HTMLElement {
  const item = screen.getByRole("heading", { level: 3, name }).closest("li");
  if (item === null) throw new Error(`No channel ${name}.`);
  return item;
}

describe("AdminHomePage", () => {
  it("Overview_shows_status_and_each_channel", async () => {
    openOverview(new Date(2026, 11, 10, 9, 30), {
      status: "Active",
      rooftops: twoStores,
      channels: [
        { channel: "Sms", accountMode: "DealerOwned", live: true },
        { channel: "Email", accountMode: "Managed", live: false },
      ],
    });
    expect(await screen.findByRole("heading", { level: 2, name: dealerName })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    expect(screen.getByText("Active")).toBeInTheDocument();
    expect(screen.getByText("Your account is active.")).toBeInTheDocument();

    const texting = channelItem("Texting");
    expect(within(texting).getByRole("link", { name: "Your own account" })).toHaveAttribute("href", paths.admin.providers);
    expect(within(texting).getByRole("link", { name: "Live" })).toHaveAttribute("href", paths.admin.onboarding);
    const email = channelItem("Email");
    expect(within(email).getByRole("link", { name: "Managed by DealerDynamo" })).toHaveAttribute("href", paths.admin.providers);
    // Live means live at every store: with two stores, not yet at all of them.
    expect(within(email).getByRole("link", { name: "Not live at every store yet" })).toHaveAttribute("href", paths.admin.onboarding);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("says Not live yet with one store, and No stores yet with none", async () => {
    const app = openOverview(new Date(2026, 11, 10, 9, 30), {
      channels: [{ channel: "Sms", accountMode: "Managed", live: false }],
    });
    expect(await screen.findByRole("link", { name: "Not live yet" })).toBeInTheDocument();
    app.unmount();

    openOverview(new Date(2026, 11, 10, 9, 30), { rooftops: [], channels: [{ channel: "Sms", accountMode: "Managed", live: false }] });
    expect(await screen.findByRole("link", { name: "No stores yet" })).toBeInTheDocument();
  });

  it("Trial_end_is_read_by_UTC_date", async () => {
    // 10 Dec at 21:00 in New York is already 11 Dec in UTC: the trial ending on 10 Dec is still running on the viewer's 10 Dec.
    const late = openOverview(new Date(2026, 11, 10, 21, 0), { status: "Trial", trialEndsAt: "2026-12-10T23:59:59Z" });
    expect(await screen.findByText("Trial until 10 Dec 2026")).toBeInTheDocument();
    expect(screen.getByText("Your trial runs until 10 Dec 2026.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    late.unmount();

    // Older data at midnight UTC: still 9 Dec in New York, but the trial ends on 10 Dec. From the viewer's 11 Dec it has ended.
    openOverview(new Date(2026, 11, 11, 0, 1), { status: "Trial", trialEndsAt: "2026-12-10T00:00:00Z" });
    expect(await screen.findByText("Trial ended 10 Dec 2026")).toBeInTheDocument();
    expect(screen.getByText("Your trial ended on 10 Dec 2026.")).toBeInTheDocument();
  });

  it("shows the area's retry state when the overview cannot be read, and the overview after Try again", async () => {
    let failing = true;
    openOverview(new Date(2026, 11, 10, 9, 30), {}, [
      http.get("/api/admin/overview", () => (failing ? problemResponse(503, "unavailable", "The service is unavailable.") : undefined)),
    ]);
    const alert = await screen.findByRole("alert");
    expect(within(alert).getByRole("heading", { name: "Your overview could not be loaded" })).toBeInTheDocument();
    // Not a blank shell: the menu and the heading stay, with the neutral name line.
    expect(screen.getByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(screen.getByText("Your dealership")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    failing = false;
    await userEvent.setup().click(within(alert).getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("heading", { level: 2, name: dealerName })).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    });
  });
});
