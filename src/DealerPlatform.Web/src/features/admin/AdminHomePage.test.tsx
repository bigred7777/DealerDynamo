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

const period = (key: string, value: string, rooftopId: string | null = null) => ({ key, value, rooftopId, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null });
const bothIncluded = [period("sms.included", "true"), period("email.included", "true")];

/** The overview as a signed-in administrator sees it, with "today" fixed (local time; tests run in New York). */
function openOverview(today: Date, data: Omit<FakeAdminOptions, "tenantId">, before: HttpHandler[] = []) {
  server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
  server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", name: dealerName, entitlements: bothIncluded, ...data }).handlers);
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

  it("A_channel_not_in_the_contract_says_so_with_no_link_to_onboarding", async () => {
    // Only email is in the contract: texting is not, at the group or at any store.
    openOverview(new Date(2026, 11, 10, 9, 30), {
      rooftops: twoStores,
      entitlements: [period("email.included", "true")],
      channels: [
        { channel: "Sms", accountMode: "Managed", live: false },
        { channel: "Email", accountMode: "Managed", live: false },
      ],
    });
    await screen.findByRole("heading", { level: 3, name: "Texting" });
    const item = channelItem("Texting");
    expect(await within(item).findByText("Not in your contract")).toBeInTheDocument();
    expect(within(item).queryByRole("link", { name: /live/i })).not.toBeInTheDocument();
    expect(within(item).queryByRole("link", { name: "Not in your contract" })).not.toBeInTheDocument();
    expect(within(channelItem("Email")).getByRole("link", { name: "Not live at every store yet" })).toHaveAttribute("href", paths.admin.onboarding);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_channel_in_the_contract_at_one_store_only_is_not_said_to_be_outside_it", async () => {
    openOverview(new Date(2026, 11, 10, 9, 30), {
      rooftops: twoStores,
      entitlements: [period("sms.included", "true", fakeRooftopId(2)), period("email.included", "true")],
      channels: [{ channel: "Sms", accountMode: "Managed", live: false }],
    });
    await screen.findByRole("heading", { level: 3, name: "Texting" });
    const texting = channelItem("Texting");
    expect(await within(texting).findByRole("link", { name: "Not live at every store yet" })).toBeInTheDocument();
    expect(within(texting).queryByText("Not in your contract")).not.toBeInTheDocument();
  });

  it("While_the_contract_is_read_or_cannot_be_read_a_channel_that_is_not_live_claims_neither", async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const app = openOverview(new Date(2026, 11, 10, 9, 30), { channels: [{ channel: "Sms", accountMode: "Managed", live: false }, { channel: "Email", accountMode: "Managed", live: true }] }, [
      http.get("/api/admin/entitlements", async () => {
        await held;
        return undefined;
      }),
    ]);
    await screen.findByRole("heading", { level: 3, name: "Texting" });
    expect(within(channelItem("Texting")).getByText("Checking your contract.")).toBeInTheDocument();
    expect(within(channelItem("Texting")).queryByRole("link", { name: /live/i })).not.toBeInTheDocument();
    // Live is the server's fact: said while the contract is read.
    expect(within(channelItem("Email")).getByRole("link", { name: "Live" })).toBeInTheDocument();
    release();
    expect(await within(channelItem("Texting")).findByRole("link", { name: "Not live yet" })).toBeInTheDocument();
    app.unmount();

    openOverview(new Date(2026, 11, 10, 9, 30), { channels: [{ channel: "Sms", accountMode: "Managed", live: false }] }, [
      http.get("/api/admin/entitlements", () => problemResponse(503, "service-unavailable", "Unavailable")),
    ]);
    await screen.findByRole("heading", { level: 3, name: "Texting" });
    expect(await within(channelItem("Texting")).findByText("We could not check your contract just now.")).toBeInTheDocument();
    expect(within(channelItem("Texting")).queryByRole("link", { name: /live|contract/i })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
