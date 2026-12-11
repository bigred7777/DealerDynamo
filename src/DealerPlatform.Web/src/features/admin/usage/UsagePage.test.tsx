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
import { fakeAdminServer, fakeSessionId, liveSession, type AdminEntitlement, type AdminUsage, type FakeAdminOptions } from "../../../test/fixtures/admin";
import { fakeRooftopId, fakeServerNow } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import { UsagePage } from "./UsagePage";
import { guideOnly, neutralStops, unreadableLine } from "./usageModel";

const tenantId = fakeMe.tenantId;
const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
const managed = [
  { channel: "Sms", accountMode: "Managed", live: true },
  { channel: "Email", accountMode: "Managed", live: true },
] satisfies FakeAdminOptions["channels"];
const period = (key: string, value: string, rooftopId: string | null = null): AdminEntitlement => ({
  key,
  value,
  rooftopId,
  effectiveFrom: "2026-01-01T00:00:00Z",
  effectiveTo: null,
});
const contract = [period("sms.included", "true"), period("sms.monthlyAllowance", "10000"), period("email.included", "true"), period("email.monthlyAllowance", "0")];
const view = (overrides: Partial<AdminUsage>): AdminUsage => ({
  channel: "Sms",
  periodStart: "2026-12-01",
  units: 0,
  allowance: 10000,
  unlimited: false,
  blocksAtAllowance: true,
  crossed80At: null,
  crossed100At: null,
  ...overrides,
});
// Email with no limit by default; each test sets an email allowance, and whether it blocks, explicitly.
const email = (overrides: Partial<AdminUsage> = {}) => view({ channel: "Email", allowance: null, unlimited: true, blocksAtAllowance: false, ...overrides });
const fixedNow = () => fakeServerNow;
const stopsOff = "Automated and marketing texts stop when the allowance is reached. Other texts, and STOP and HELP replies, are still sent.";
const stopsOn = "All texts stop when the allowance is reached, except STOP and HELP replies, which are still sent.";
const emailStopsOff = "Automated and marketing emails stop when the allowance is reached. Other emails are still sent.";
const emailStopsOn = "All emails stop when the allowance is reached.";

type Options = Omit<FakeAdminOptions, "tenantId">;

function renderPage(options: Options = {}, mode: "dealer" | "viewAs" = "dealer", harness = false, before: HttpHandler[] = []) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    rooftops: [north, south],
    channels: managed,
    entitlements: contract,
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  server.use(...before);
  const page = harness ? <Harness /> : <UsagePage now={fixedNow} />;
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
      {shown && <UsagePage now={fixedNow} />}
    </>
  );
}

async function store(name: string): Promise<HTMLElement> {
  return screen.findByRole("region", { name });
}

function channel(scope: HTMLElement, name: string): HTMLElement {
  return within(scope).getByRole("group", { name });
}

const reads = (fake: ReturnType<typeof fakeAdminServer>, path: string) => fake.requests.filter((r) => r.method === "GET" && r.path === path).length;

describe("UsagePage", () => {
  it("Usage_is_shown_per_store_and_channel_with_figures_in_text", async () => {
    renderPage({ usage: { [north.rooftopId]: [view({ units: 2500 }), email({ units: 40 })] } });
    const northCard = await store(north.name);
    const texting = channel(northCard, "Texting");
    expect(texting).toHaveTextContent("2,500 texts sent this month");
    expect(texting).toHaveTextContent("Allowance: 10,000 texts");
    const bar = within(texting).getByRole("progressbar", { name: `Texts sent this month at ${north.name}` });
    expect(bar).toHaveAttribute("aria-valuetext", "2,500 of 10,000 texts, 25%");
    // The figures are on screen in words too, not only in the bar.
    expect(texting).toHaveTextContent("2,500 of 10,000 texts, 25%");
    expect(channel(northCard, "Email")).toHaveTextContent("40 emails sent this month");
    // A store with no sends (built by the fake as the server does).
    expect(channel(await store(south.name), "Texting")).toHaveTextContent("0 texts sent this month");
    // Stores in the server's order, no group entry without figures; the month, with its time zone note.
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual([north.name, south.name]);
    expect(screen.getByText("Figures are for December 2026. Each store's month follows that store's own time zone.")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Messages_not_tied_to_a_store_are_shown_first_when_there_are_any", async () => {
    renderPage({ usage: { group: [view({ units: 12 }), email()] } });
    await store(north.name);
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual(["Messages not tied to a store", north.name, south.name]);
    expect(channel(await store("Messages not tied to a store"), "Texting")).toHaveTextContent("12 texts sent this month");
  });

  it("Eighty_and_hundred_percent_marks_are_dated", async () => {
    renderPage({
      usage: {
        // 9 Dec 2026 at 2:30 UTC is 8 Dec in New York: the viewer's local date of the instant.
        [north.rooftopId]: [
          view({ units: 8214, crossed80At: "2026-12-09T02:30:00Z" }),
          // Exactly 80%: at the mark.
          email({ units: 400, allowance: 500, unlimited: false, blocksAtAllowance: true, crossed80At: "2026-12-05T15:00:00Z" }),
        ],
        [south.rooftopId]: [
          view({ units: 10400, crossed80At: "2026-12-03T15:00:00Z", crossed100At: "2026-12-09T15:00:00Z" }),
          // Exactly 100%: at the allowance.
          email({ units: 500, allowance: 500, unlimited: false, blocksAtAllowance: true, crossed80At: "2026-12-02T15:00:00Z", crossed100At: "2026-12-06T15:00:00Z" }),
        ],
      },
      entitlements: [...contract.filter((e) => e.key !== "email.monthlyAllowance"), period("email.monthlyAllowance", "500")],
    });
    const northCard = await store(north.name);
    expect(within(channel(northCard, "Texting")).getByText("Warned at 80% on 8 Dec 2026")).toBeInTheDocument();
    expect(within(channel(northCard, "Email")).getByText("Warned at 80% on 5 Dec 2026")).toBeInTheDocument();
    const southCard = await store(south.name);
    const southTexting = channel(southCard, "Texting");
    expect(within(southTexting).getByText("Reached the allowance on 9 Dec 2026")).toBeInTheDocument();
    // The 100% mark replaces the 80% one.
    expect(within(southTexting).queryByText(/Warned at 80%/)).not.toBeInTheDocument();
    const southEmail = channel(southCard, "Email");
    expect(within(southEmail).getByText("Reached the allowance on 6 Dec 2026")).toBeInTheDocument();
    expect(within(southEmail).queryByText(/Warned at 80%/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Marks_show_only_while_the_figures_are_at_or_past_them", async () => {
    renderPage({
      usage: {
        // Stamped earlier this month, then the allowance was raised: now at 40%.
        [north.rooftopId]: [view({ units: 4000, crossed80At: "2026-12-03T15:00:00Z", crossed100At: "2026-12-05T15:00:00Z" }), email()],
        // At 85% with no stamp (the allowance was lowered): undated.
        [south.rooftopId]: [view({ units: 8500 }), email()],
      },
    });
    expect(within(channel(await store(north.name), "Texting")).queryByText(/Reached|Warned|At the allowance/)).not.toBeInTheDocument();
    expect(within(channel(await store(south.name), "Texting")).getByText("At 85% of the allowance")).toBeInTheDocument();
  });

  it("Blocking_and_guide_only_are_told_apart", async () => {
    renderPage({
      channels: [
        { channel: "Sms", accountMode: "Managed", live: true },
        { channel: "Email", accountMode: "DealerOwned", live: true },
      ],
      entitlements: [...contract.filter((e) => e.key !== "email.monthlyAllowance"), period("email.monthlyAllowance", "500"), period("allowance.blockEssential", "true", south.rooftopId)],
      usage: {
        [north.rooftopId]: [view({ units: 100 }), email({ units: 450, allowance: 500, unlimited: false, blocksAtAllowance: false, crossed80At: "2026-12-04T15:00:00Z" })],
        [south.rooftopId]: [view({ units: 100 }), email({ allowance: 500, unlimited: false })],
      },
    });
    const northCard = await store(north.name);
    expect(within(channel(northCard, "Texting")).getByText(stopsOff)).toBeInTheDocument();
    const northEmail = channel(northCard, "Email");
    expect(within(northEmail).getByText(guideOnly)).toBeInTheDocument();
    expect(within(northEmail).queryByText(/stop/)).not.toBeInTheDocument();
    // Dealer-owned channels are alerted too, so the mark shows.
    expect(within(northEmail).getByText("Warned at 80% on 4 Dec 2026")).toBeInTheDocument();
    // The store's own "block essential messages too".
    expect(within(channel(await store(south.name), "Texting")).getByText(stopsOn)).toBeInTheDocument();
  });

  it("Blocking_email_says_which_emails_stop", async () => {
    renderPage({
      entitlements: [...contract.filter((e) => e.key !== "email.monthlyAllowance"), period("email.monthlyAllowance", "500"), period("allowance.blockEssential", "true", south.rooftopId)],
      usage: {
        [north.rooftopId]: [view({}), email({ units: 10, allowance: 500, unlimited: false, blocksAtAllowance: true })],
        [south.rooftopId]: [view({}), email({ units: 10, allowance: 500, unlimited: false, blocksAtAllowance: true })],
      },
    });
    const northEmail = channel(await store(north.name), "Email");
    expect(within(northEmail).getByText(emailStopsOff)).toBeInTheDocument();
    expect(within(northEmail).queryByText(emailStopsOn)).not.toBeInTheDocument();
    const southEmail = channel(await store(south.name), "Email");
    expect(within(southEmail).getByText(emailStopsOn)).toBeInTheDocument();
    expect(within(southEmail).queryByText(emailStopsOff)).not.toBeInTheDocument();
    // Neither mentions STOP or HELP (those replies are texts).
    expect(within(southEmail).queryByText(/STOP/)).not.toBeInTheDocument();
  });

  it("The_group_entry_outside_the_contract_says_so_for_messages_not_tied_to_a_store", async () => {
    renderPage({
      entitlements: [period("sms.included", "true", north.rooftopId), period("sms.included", "true", south.rooftopId)],
      usage: { group: [view({ units: 4, allowance: null, unlimited: true, blocksAtAllowance: false }), email()] },
    });
    expect(channel(await store("Messages not tied to a store"), "Texting")).toHaveTextContent("Texting is not in your contract for messages not tied to a store.");
  });

  it("Unlimited_has_no_bar", async () => {
    renderPage({ usage: { [north.rooftopId]: [view({ units: 70, allowance: null, unlimited: true, blocksAtAllowance: false }), email({ units: 3 })] } });
    const northCard = await store(north.name);
    const texting = channel(northCard, "Texting");
    // The staff console's words for an allowance of 0.
    expect(texting).toHaveTextContent("Allowance: No limit");
    expect(within(texting).queryByRole("progressbar")).not.toBeInTheDocument();
    expect(within(texting).queryByText(/stop|guide only/)).not.toBeInTheDocument();
    expect(within(channel(northCard, "Email")).queryByRole("progressbar")).not.toBeInTheDocument();
  });

  it("A_channel_outside_the_contract_says_so_instead_of_no_limit", async () => {
    // The server sends "unlimited" for a channel the contract does not include (built so by the fake).
    renderPage({ entitlements: [period("sms.included", "true"), period("sms.monthlyAllowance", "10000"), period("email.included", "true", north.rooftopId)] });
    const southEmail = channel(await store(south.name), "Email");
    expect(southEmail).toHaveTextContent("Email is not in your contract for this store.");
    expect(southEmail).not.toHaveTextContent("No limit");
    expect(within(southEmail).queryByRole("progressbar")).not.toBeInTheDocument();
    expect(channel(await store(north.name), "Email")).toHaveTextContent("Allowance: No limit");
  });

  it("A_contract_that_cannot_be_read_still_shows_the_figures", async () => {
    renderPage({ usage: { [north.rooftopId]: [view({ units: 9000 }), email()] } }, "dealer", false, [
      http.get("/api/admin/entitlements", () => problemResponse(503, "unavailable", "Service unavailable")),
    ]);
    const northCard = await store(north.name);
    expect(screen.getByText("We could not check your contract just now, so a channel may show no limit where it is not in your contract.")).toBeInTheDocument();
    const texting = channel(northCard, "Texting");
    expect(texting).toHaveTextContent("9,000 of 10,000 texts, 90%");
    for (const line of neutralStops) expect(within(texting).getByText(line)).toBeInTheDocument();
    expect(channel(northCard, "Email")).toHaveTextContent("Allowance: No limit or not in your contract");
  });

  it("Terms_that_cannot_be_read_show_the_count_without_a_bar", async () => {
    renderPage({ usage: { [north.rooftopId]: [view({ units: 321, allowance: null, unlimited: false, blocksAtAllowance: false }), email()] } });
    const texting = channel(await store(north.name), "Texting");
    expect(texting).toHaveTextContent("321 texts sent this month");
    expect(within(texting).getByText(unreadableLine)).toBeInTheDocument();
    expect(within(texting).queryByRole("progressbar")).not.toBeInTheDocument();
  });

  it("Unknown_channel_and_store_are_shown_by_their_codes_not_dropped", async () => {
    const stranger = fakeRooftopId(7);
    renderPage({ rooftops: [north] }, "dealer", false, [
      http.get("/api/admin/usage/stores", () =>
        Response.json([
          { rooftopId: null, usage: [] },
          { rooftopId: north.rooftopId, usage: [view({}), view({ channel: "Fax" as AdminUsage["channel"], units: 2, allowance: null, unlimited: true, blocksAtAllowance: false })] },
          { rooftopId: stranger, usage: [view({ units: 5 })] },
        ]),
      ),
    ]);
    const fax = channel(await store(north.name), "Fax");
    expect(fax).toHaveTextContent("2 messages sent this month");
    expect(fax).toHaveTextContent("Allowance: No limit");
    expect(fax).not.toHaveTextContent("Allowance: 0");
    expect(channel(await store("A store not on your list yet"), "Texting")).toHaveTextContent("5 texts sent this month");
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual([north.name, "A store not on your list yet"]);
  });

  it("One_request_per_visit", async () => {
    const user = userEvent.setup();
    const { fake, queryClient } = renderPage({}, "dealer", true);
    await store(north.name);
    expect([reads(fake, "/api/admin/usage/stores"), reads(fake, "/api/admin/entitlements")]).toEqual([1, 1]);
    // Refresh re-reads the usage once (busy while it runs: a second press does nothing), and nothing else.
    const held = fake.hold("GET", "/api/admin/usage/stores");
    const refresh = screen.getByRole("button", { name: "Refresh" });
    await user.click(refresh);
    await held.arrived;
    expect(refresh).toHaveAttribute("aria-disabled", "true");
    await user.click(refresh);
    held.release();
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    expect([reads(fake, "/api/admin/usage/stores"), reads(fake, "/api/admin/entitlements"), reads(fake, "/api/admin/overview")]).toEqual([2, 1, 1]);
    // A new visit reads the usage again; never polled.
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await waitFor(() => {
      expect(queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).filter((q) => JSON.stringify(q.queryKey).includes("usage"))).toEqual([]);
    });
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await store(north.name);
    await waitFor(() => { expect(reads(fake, "/api/admin/usage/stores")).toBe(3); });
    // The contract is read again on the new visit too (and only once).
    await waitFor(() => { expect(reads(fake, "/api/admin/entitlements")).toBe(2); });
    const query = queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).find((q) => JSON.stringify(q.queryKey).includes("usage"));
    expect((query?.options as { refetchInterval?: unknown } | undefined)?.refetchInterval).toBe(false);
  });

  it("Viewing_as_the_dealer_reads_once_with_the_session", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({}, "viewAs", true);
    await store(north.name);
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await store(north.name);
    expect([reads(fake, "/api/admin/usage/stores"), reads(fake, "/api/admin/entitlements")]).toEqual([1, 1]);
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    const pageReads = fake.requests.filter((r) => r.path === "/api/admin/usage/stores" || r.path === "/api/admin/entitlements");
    expect(pageReads).toHaveLength(3);
    expect(pageReads.every((r) => r.tenantHeader === tenantId && r.sessionHeader === fakeSessionId(1))).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_refresh_keeps_the_last_figures_and_says_so", async () => {
    const user = userEvent.setup();
    let fail = false;
    renderPage({}, "dealer", false, [http.get("/api/admin/usage/stores", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined))]);
    await store(north.name);
    fail = true;
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByText("Your usage could not be refreshed. What you see is from the last read.")).toBeInTheDocument();
    expect(screen.getByText("Your usage could not be refreshed")).toBeInTheDocument();
    expect(await store(north.name)).toBeInTheDocument();
  });

  it("A_failed_read_says_so_with_Try_again", async () => {
    const user = userEvent.setup();
    let fail = true;
    renderPage({}, "dealer", false, [http.get("/api/admin/usage/stores", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined))]);
    expect(await screen.findByRole("heading", { level: 2, name: "Your usage could not be loaded" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await store(north.name)).toBeInTheDocument();
  });

  it("No_stores_says_so", async () => {
    renderPage({ rooftops: [] });
    expect(await screen.findByText("You have no stores yet, so there is no usage to show.")).toBeInTheDocument();
  });

  it("Is_the_usage_page_of_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north], channels: managed, entitlements: contract }).handlers);
    const routeTable = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 10, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(paths.admin.usage, undefined, { routes: routeTable });
    expect(await screen.findByRole("heading", { level: 1, name: "Usage" })).toBeInTheDocument();
    expect(await store(north.name)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
