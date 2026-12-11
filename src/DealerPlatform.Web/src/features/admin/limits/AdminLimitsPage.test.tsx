import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, type HttpHandler } from "msw";
import { useState } from "react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { fakeAdminServer, fakeSessionId, liveSession, type AdminEntitlement, type FakeAdminOptions } from "../../../test/fixtures/admin";
import { fakeRooftopId, fakeServerNow } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import { AdminLimitsPage, approvalMeaning, closingLine, consentOffLine } from "./AdminLimitsPage";

const tenantId = fakeMe.tenantId;
const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
const managed = [
  { channel: "Sms", accountMode: "Managed", live: false },
  { channel: "Email", accountMode: "Managed", live: false },
] satisfies FakeAdminOptions["channels"];
const period = (key: string, value: string, overrides: Partial<AdminEntitlement> = {}): AdminEntitlement => ({
  key,
  value,
  rooftopId: null,
  effectiveFrom: "2026-01-01T00:00:00Z",
  effectiveTo: null,
  ...overrides,
});
const fixedNow = () => fakeServerNow;
const sourceA = { leadSourceId: "00000000-0000-4000-8000-0000000000c1", leadSourceName: "Example Leads", approvedAt: "2026-11-03T02:30:00Z" };

type Options = Omit<FakeAdminOptions, "tenantId">;

function renderPage(options: Options = {}, mode: "dealer" | "viewAs" = "dealer", harness = false, before: HttpHandler[] = []) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    rooftops: [north, south],
    channels: managed,
    entitlements: [period("sms.included", "true")],
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  server.use(...before);
  const page = harness ? <Harness /> : <AdminLimitsPage now={fixedNow} />;
  const ui =
    mode === "dealer" ? (
      <DealerTestArea tenantId={tenantId}>{page}</DealerTestArea>
    ) : (
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
        {page}
      </ViewAsTestArea>
    );
  return { fake, ...renderWithProviders(ui) };
}

function Harness() {
  const [shown, setShown] = useState(true);
  return (
    <>
      <button type="button" onClick={() => { setShown((s) => !s); }}>
        {shown ? "Leave the page" : "Open the page"}
      </button>
      {shown && <AdminLimitsPage now={fixedNow} />}
    </>
  );
}

/** The cells of the rows of the table named `caption`, each row as its text cells. */
async function table(caption: string): Promise<string[][]> {
  const found = await screen.findByRole("table", { name: caption });
  return within(found)
    .getAllByRole("row")
    .slice(1)
    .map((row) => [...row.querySelectorAll("th, td")].map((cell) => cell.textContent));
}

const reads = (fake: ReturnType<typeof fakeAdminServer>, path: string) => fake.requests.filter((r) => r.method === "GET" && r.path === path).length;

describe("AdminLimitsPage", () => {
  it("Limits_in_effect_and_scheduled_changes_are_shown_in_words", async () => {
    renderPage({
      entitlements: [
        period("sms.included", "true"),
        // Saved "today" in the evening in New York: read by the local date (1 Mar), not the UTC date (2 Mar).
        period("sms.monthlyAllowance", "10000", { effectiveFrom: "2026-03-02T02:30:00Z", effectiveTo: "2027-01-01T00:00:00Z" }),
        period("sms.monthlyAllowance", "15000", { effectiveFrom: "2027-01-01T00:00:00Z" }),
        // A period that has ended (the server leaves it out) and a cancelled scheduled change (the server sends it): neither shown.
        period("email.included", "true", { effectiveFrom: "2025-01-01T00:00:00Z", effectiveTo: "2025-06-01T00:00:00Z" }),
        period("email.monthlyAllowance", "500", { effectiveFrom: "2027-02-01T00:00:00Z", effectiveTo: "2027-02-01T00:00:00Z" }),
      ],
    });
    const texting = await table("Texting limits");
    expect(texting[0]).toEqual(["Texting included", "Yes", "Whole group", "1 Jan 2026"]);
    expect(texting[1]).toEqual(["Monthly text allowance", "10,000 texts", "Whole group", "1 Mar 2026 to 1 Jan 2027"]);
    expect(texting).toContainEqual(["Phone numbers per store", "1", "Whole group", "Default"]);
    const email = await table("Email limits");
    // The staff words: "No" and "No limit".
    expect(email[0]).toEqual(["Email included", "No", "Whole group", "Default"]);
    expect(email[1]).toEqual(["Monthly email allowance", "No limit", "Whole group", "Default"]);
    expect(await table("At the allowance limits")).toEqual([["Block essential messages too", "No", "Whole group", "Default"]]);
    expect(within(screen.getByRole("list", { name: "Scheduled changes" })).getAllByRole("listitem").map((li) => li.textContent)).toEqual([
      "Monthly text allowance changes to 15,000 texts for the whole group on 1 Jan 2027.",
    ]);
    expect(screen.getByText(closingLine)).toBeInTheDocument();
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual([
      "Texting",
      "Email",
      "At the allowance",
      "Scheduled changes",
      "Approved lead sources",
    ]);
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Store_limits_are_named_by_store", async () => {
    renderPage({
      entitlements: [
        period("sms.included", "true"),
        period("sms.monthlyAllowance", "10000"),
        period("sms.monthlyAllowance", "2000", { rooftopId: south.rooftopId }),
        period("sms.monthlyAllowance", "3000", { rooftopId: north.rooftopId, effectiveFrom: "2027-01-01T00:00:00Z" }),
      ],
    });
    const texting = await table("Texting limits");
    expect(texting.filter((r) => r[0] === "Monthly text allowance").map((r) => [r[1], r[2]])).toEqual([
      ["10,000 texts", "Whole group"],
      ["2,000 texts", south.name],
    ]);
    expect(screen.getByText(`Monthly text allowance changes to 3,000 texts for ${north.name} on 1 Jan 2027.`)).toBeInTheDocument();
  });

  it("Nothing_can_be_changed_here", async () => {
    renderPage({
      entitlements: [period("sms.included", "true"), period("sms.monthlyAllowance", "15000", { effectiveFrom: "2027-01-01T00:00:00Z" })],
      leadSources: [sourceA],
    });
    await table("Texting limits");
    await table("Your approved lead sources");
    // Everything that can take focus or be operated: only the tables' scroll regions (focusable so the keyboard can scroll them).
    const focusable = [
      ...document.body.querySelectorAll(
        'button, a[href], input, select, textarea, summary, [contenteditable]:not([contenteditable="false"]), [tabindex]:not([tabindex="-1"])',
      ),
    ];
    const scrollRegions = screen.getAllByRole("table").map((t) => t.parentElement);
    expect(focusable.length).toBeGreaterThan(0);
    for (const element of focusable) {
      expect(scrollRegions).toContain(element);
      expect(element).toHaveAttribute("role", "region");
    }
    // Nothing with an interactive role either, focusable or not.
    for (const role of ["button", "link", "checkbox", "switch", "radio", "textbox", "combobox", "slider", "spinbutton", "menuitem", "tab"] as const) {
      expect(screen.queryAllByRole(role)).toEqual([]);
    }
    expect(screen.queryByText(/reason|contract reference/i)).not.toBeInTheDocument();
  });

  it("Approved_lead_sources_are_listed_with_their_day", async () => {
    const sourceB = { leadSourceId: "00000000-0000-4000-8000-0000000000c2", leadSourceName: "Example Partner Leads", approvedAt: "2026-12-01T15:00:00Z" };
    renderPage({ entitlements: [period("sms.allowThirdPartyLeadConsent", "true")], leadSources: [sourceB, sourceA] });
    // In approval order; the day is the viewer's local date of the instant (2:30 UTC on 3 Nov is 2 Nov in New York).
    expect(await table("Your approved lead sources")).toEqual([
      ["Example Leads", "2 Nov 2026"],
      ["Example Partner Leads", "1 Dec 2026"],
    ]);
    expect(screen.getByText(approvalMeaning)).toBeInTheDocument();
    expect(screen.queryByText(consentOffLine)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("No_approved_lead_sources_says_none_yet", async () => {
    renderPage({ leadSources: [] });
    const section = await screen.findByRole("region", { name: "Approved lead sources" });
    expect(within(section).getByText("None yet")).toBeInTheDocument();
    expect(within(section).queryByRole("table")).not.toBeInTheDocument();
  });

  it("Third_party_consent_off_everywhere_says_the_list_has_no_effect", async () => {
    const first = renderPage({ leadSources: [sourceA] });
    expect(await screen.findByText(consentOffLine)).toBeInTheDocument();
    first.unmount();
    // On at one store: the list has an effect there.
    renderPage({ entitlements: [period("sms.allowThirdPartyLeadConsent", "true", { rooftopId: north.rooftopId })], leadSources: [sourceA] });
    await table("Your approved lead sources");
    expect(screen.queryByText(consentOffLine)).not.toBeInTheDocument();
  });

  it("Account_rows_follow_the_connection_in_the_dealers_words", async () => {
    renderPage({
      channels: [
        { channel: "Sms", accountMode: "DealerOwned", live: false },
        { channel: "Email", accountMode: "Managed", live: false },
      ],
      // The contract says managed for texting; the connection decides otherwise. Email's contract agrees with the connection.
      entitlements: [period("sms.included", "true"), period("email.dealerOwnedAccount", "false")],
    });
    const texting = await table("Texting limits");
    expect(texting).toContainEqual(["Account", "Your own account", "Whole group", "Set by your provider connection, not your contract"]);
    expect(await table("Email limits")).toContainEqual(["Account", "Managed by DealerDynamo", "Whole group", "1 Jan 2026"]);
    expect(screen.queryByText(/Dealer's own account/)).not.toBeInTheDocument();
    // No staff help texts.
    expect(screen.queryByText(/Who owns the Twilio account/)).not.toBeInTheDocument();
  });

  it("A_scheduled_account_change_is_in_the_dealers_words", async () => {
    renderPage({ entitlements: [period("sms.dealerOwnedAccount", "true", { effectiveFrom: "2027-01-01T00:00:00Z" })] });
    expect(await screen.findByText("Your contract changes texting to your own account on 1 Jan 2027.")).toBeInTheDocument();
  });

  it("Scheduled_changes_share_one_date_rule", async () => {
    renderPage({
      entitlements: [
        period("sms.included", "true"),
        // Not at midnight UTC: by the viewer's local date (2:30 UTC on 2 Feb is 1 Feb in New York), the end too.
        period("sms.numbersPerRooftop", "3", { effectiveFrom: "2027-02-02T02:30:00Z", effectiveTo: "2027-03-02T02:30:00Z" }),
        period("email.dealerOwnedAccount", "true", { effectiveFrom: "2027-04-02T02:30:00Z" }),
        // At midnight UTC: by its UTC date.
        period("sms.monthlyAllowance", "2000", { effectiveFrom: "2027-01-01T00:00:00Z" }),
      ],
    });
    expect(within(await screen.findByRole("list", { name: "Scheduled changes" })).getAllByRole("listitem").map((li) => li.textContent)).toEqual([
      "Monthly text allowance changes to 2,000 texts for the whole group on 1 Jan 2027.",
      "Phone numbers per store changes to 3 for the whole group on 1 Feb 2027, until 1 Mar 2027.",
      "Your contract changes email to your own account on 1 Apr 2027.",
    ]);
  });

  it("The_clock_decides_what_is_in_effect_and_what_is_scheduled", async () => {
    const entitlements = [
      period("sms.included", "true"),
      period("sms.monthlyAllowance", "10000", { effectiveTo: "2027-01-01T00:00:00Z" }),
      period("sms.monthlyAllowance", "15000", { effectiveFrom: "2027-01-01T00:00:00Z" }),
    ];
    const at = (iso: string) => () => new Date(iso);
    // The fake server's clock is set before both periods end, so it sends both; the page's clock decides.
    const fake = fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north, south], channels: managed, entitlements, now: at("2026-12-10T15:00:00Z") });
    server.use(...fake.handlers);
    const first = renderWithProviders(
      <DealerTestArea tenantId={tenantId}>
        <AdminLimitsPage now={at("2027-01-01T00:00:00Z")} />
      </DealerTestArea>,
    );
    expect((await table("Texting limits")).find((r) => r[0] === "Monthly text allowance")).toEqual([
      "Monthly text allowance",
      "15,000 texts",
      "Whole group",
      "1 Jan 2027",
    ]);
    expect(screen.getByText("No changes are scheduled.")).toBeInTheDocument();
    first.unmount();

    renderWithProviders(
      <DealerTestArea tenantId={tenantId}>
        <AdminLimitsPage now={at("2026-12-31T23:59:59.999Z")} />
      </DealerTestArea>,
    );
    expect((await table("Texting limits")).find((r) => r[0] === "Monthly text allowance")).toEqual([
      "Monthly text allowance",
      "10,000 texts",
      "Whole group",
      "1 Jan 2026 to 1 Jan 2027",
    ]);
    expect(screen.getByText("Monthly text allowance changes to 15,000 texts for the whole group on 1 Jan 2027.")).toBeInTheDocument();
  });

  it("A_store_not_on_the_list_is_named_so_and_shown_last", async () => {
    const stranger = fakeRooftopId(7);
    renderPage({
      entitlements: [
        period("sms.included", "true"),
        period("sms.monthlyAllowance", "10000"),
        period("sms.monthlyAllowance", "100", { rooftopId: stranger }),
        period("sms.monthlyAllowance", "2000", { rooftopId: south.rooftopId }),
        period("sms.numbersPerRooftop", "2", { rooftopId: stranger, effectiveFrom: "2027-01-01T00:00:00Z" }),
      ],
    });
    const texting = await table("Texting limits");
    expect(texting.filter((r) => r[0] === "Monthly text allowance").map((r) => r[2])).toEqual(["Whole group", south.name, "A store not on your list yet"]);
    expect(screen.queryByText(/Store no longer listed/)).not.toBeInTheDocument();
    expect(screen.getByText("Phone numbers per store changes to 2 for a store not on your list yet on 1 Jan 2027.")).toBeInTheDocument();
  });

  it("Unknown_key_is_shown_by_its_code_not_dropped", async () => {
    renderPage({ entitlements: [period("sms.included", "true"), period("sms.futureThing", "7", { rooftopId: north.rooftopId })] });
    expect(await table("Other limits")).toEqual([
      // As on the staff page: no whole-group row for an unknown key set only for a store.
      ["sms.futureThing", "7", north.name, "1 Jan 2026"],
    ]);
    expect(screen.getByText("Limits we do not have a name for yet, shown by their code.")).toBeInTheDocument();
  });

  it("Each_visit_reads_again_in_dealer_mode", async () => {
    const user = userEvent.setup();
    const { fake, queryClient } = renderPage({}, "dealer", true);
    await table("Texting limits");
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await waitFor(() => {
      expect(queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).filter((q) => /entitlements|lead-sources/.test(JSON.stringify(q.queryKey)))).toEqual([]);
    });
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await table("Texting limits");
    await waitFor(() => { expect([reads(fake, "/api/admin/entitlements"), reads(fake, "/api/admin/lead-sources")]).toEqual([2, 2]); });
  });

  it("Viewing_as_the_dealer_reads_once_with_the_session", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({ leadSources: [sourceA] }, "viewAs", true);
    await table("Texting limits");
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await table("Your approved lead sources");
    expect([reads(fake, "/api/admin/entitlements"), reads(fake, "/api/admin/lead-sources")]).toEqual([1, 1]);
    const pageReads = fake.requests.filter((r) => r.path === "/api/admin/entitlements" || r.path === "/api/admin/lead-sources");
    expect(pageReads.every((r) => r.tenantHeader === tenantId && r.sessionHeader === fakeSessionId(1))).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_read_says_so_with_Try_again", async () => {
    const user = userEvent.setup();
    let fail = true;
    renderPage({ leadSources: [sourceA] }, "dealer", false, [
      http.get("/api/admin/entitlements", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined)),
    ]);
    expect(await screen.findByRole("heading", { level: 2, name: "Your contract limits could not be loaded" })).toBeInTheDocument();
    // The lead sources still show.
    expect(await table("Your approved lead sources")).toHaveLength(1);
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await table("Texting limits")).not.toHaveLength(0);
  });

  it("Lead_sources_that_cannot_be_read_say_so_on_their_own", async () => {
    renderPage({}, "dealer", false, [http.get("/api/admin/lead-sources", () => problemResponse(503, "unavailable", "Service unavailable"))]);
    expect(await screen.findByRole("heading", { level: 3, name: "Your approved lead sources could not be loaded" })).toBeInTheDocument();
    expect(await table("Texting limits")).not.toHaveLength(0);
  });

  it("A_refused_read_shows_the_access_wording", async () => {
    renderPage({}, "dealer", false, [http.get("/api/admin/entitlements", () => problemResponse(403, "forbidden", "Forbidden"))]);
    expect(await screen.findByRole("heading", { level: 2, name: "You do not have access to this right now" })).toBeInTheDocument();
  });

  it("Is_the_limits_page_of_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north], channels: managed }).handlers);
    const routeTable = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 10, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(paths.admin.limits, undefined, { routes: routeTable });
    expect(await screen.findByRole("heading", { level: 1, name: "Contract and limits" })).toBeInTheDocument();
    expect(await table("Texting limits")).not.toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
