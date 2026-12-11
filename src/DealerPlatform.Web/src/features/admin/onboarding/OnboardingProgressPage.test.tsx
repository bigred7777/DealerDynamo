import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, type HttpHandler } from "msw";
import { StrictMode, useState } from "react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { adminOnboarding, fakeAdminServer, fakeSessionId, liveSession, type FakeAdminOptions } from "../../../test/fixtures/admin";
import { fakeRooftopId, fakeServerNow } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import { OnboardingProgressPage } from "./OnboardingProgressPage";

const tenantId = fakeMe.tenantId;
const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
const managed = [
  { channel: "Sms", accountMode: "Managed", live: false },
  { channel: "Email", accountMode: "Managed", live: false },
] satisfies FakeAdminOptions["channels"];
const period = (key: string, value: string, rooftopId: string | null = null, effectiveFrom = "2026-01-01T00:00:00Z") => ({
  key,
  value,
  rooftopId,
  effectiveFrom,
  effectiveTo: null,
});
const bothIncluded = [period("sms.included", "true"), period("email.included", "true")];
const whoDoesWhat = "DealerDynamo staff run these steps. If a step needs something from you, it says so here.";
const fixedNow = () => fakeServerNow;

type Options = Omit<FakeAdminOptions, "tenantId">;

function renderPage(options: Options = {}, mode: "dealer" | "viewAs" = "dealer", harness = false, before: HttpHandler[] = []) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    rooftops: [north, south],
    channels: managed,
    entitlements: bothIncluded,
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  // Handlers that answer before the fake (they may fall through to it).
  server.use(...before);
  // In the app the shell puts every page inside its <main>; here too, so axe judges the page as it is shown.
  const page = <main>{harness ? <Harness /> : <OnboardingProgressPage now={fixedNow} />}</main>;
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

/** The page, and a way to leave it and come back without leaving the area. */
function Harness() {
  const [shown, setShown] = useState(true);
  return (
    <>
      <button type="button" onClick={() => { setShown((s) => !s); }}>
        {shown ? "Leave the page" : "Open the page"}
      </button>
      {shown && <OnboardingProgressPage now={fixedNow} />}
    </>
  );
}

async function channel(name: "Texting" | "Email" | "Other steps"): Promise<HTMLElement> {
  return screen.findByRole("region", { name });
}

function unit(within_: HTMLElement, name: string): HTMLElement {
  return within(within_).getByRole("group", { name });
}

/** The list item of the step called `name` in `scope`. */
function stepItem(scope: HTMLElement, name: string): HTMLElement {
  const item = within(scope).getByText(name, { selector: "[data-step-name]" }).closest("li");
  if (item === null) throw new Error(`No step ${name}.`);
  return item;
}

const reads = (fake: ReturnType<typeof fakeAdminServer>, path: string) => fake.requests.filter((r) => r.method === "GET" && r.path === path).length;

describe("OnboardingProgressPage", () => {
  it("Steps_are_grouped_by_channel_then_store_by_name", async () => {
    renderPage({ rooftops: [north, south], onboardingRows: [{ track: "SmsBrand", rooftopId: south.rooftopId, step: "business-profile", status: "Done" }] });
    const texting = await channel("Texting");
    expect(within(texting).getByRole("heading", { level: 2, name: "Texting" })).toBeInTheDocument();
    expect(within(texting).getByText(whoDoesWhat)).toBeInTheDocument();
    expect(within(texting).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toEqual(["Your dealership", north.name, south.name]);
    // A store under its own registration: its registration first, then its texting steps.
    expect(within(unit(texting, south.name)).getAllByRole("heading", { level: 4 }).map((h) => h.textContent)).toEqual([
      "Registered under this store's own tax ID",
      "Texting at this store",
    ]);
    const email = await channel("Email");
    expect(within(email).getByText(whoDoesWhat)).toBeInTheDocument();
    expect(within(email).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toEqual(["Your dealership"]);
    // Sections in order: Texting, then Email.
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual(["Texting", "Email"]);
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Each_status_has_its_words", async () => {
    renderPage({
      onboardingRows: [
        { track: "SmsBrand", rooftopId: null, step: "business-profile", status: "Done" },
        { track: "SmsBrand", rooftopId: null, step: "brand", status: "WaitingOnProvider" },
        { track: "SmsBrand", rooftopId: null, step: "campaign", status: "ActionRequired" },
        { track: "SmsBrand", rooftopId: null, step: "messaging-service", status: "InProgress" },
        { track: "SmsBrand", rooftopId: null, step: "carrier-optout", status: "Failed" },
      ],
    });
    const group = unit(await channel("Texting"), "Your dealership");
    expect(stepItem(group, "Business registration with Twilio")).toHaveTextContent("Done");
    expect(stepItem(group, "Brand registration with the carriers")).toHaveTextContent("Waiting");
    expect(stepItem(group, "Texting campaign approval")).toHaveTextContent("Needs attention");
    expect(stepItem(group, "Texting connected to DealerDynamo")).toHaveTextContent("In progress");
    expect(stepItem(group, "STOP replies checked")).toHaveTextContent("Failed");
    expect(stepItem(unit(await channel("Texting"), north.name), "Test text")).toHaveTextContent("Not started");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Last_change_is_shown_with_its_date_time_and_zone", async () => {
    renderPage({ onboardingRows: [{ track: "SmsRooftop", rooftopId: north.rooftopId, step: "number", status: "Done", updatedAt: "2026-12-09T15:04:00Z" }] });
    const store = unit(await channel("Texting"), north.name);
    expect(stepItem(store, "Phone number for the store")).toHaveTextContent("Last changed 9 Dec 2026, 10:04 AM EST");
    // A step that never started has no time.
    expect(stepItem(store, "Test text")).not.toHaveTextContent("Last changed");
  });

  it("Server_message_is_shown_as_given", async () => {
    renderPage({
      onboardingRows: [
        { track: "SmsRooftop", rooftopId: north.rooftopId, step: "test-send", status: "Done", lastError: "test-send-pending" },
        { track: "SmsBrand", rooftopId: null, step: "brand", status: "ActionRequired", lastError: "Twilio said something about brand BN0000" },
      ],
    });
    const texting = await channel("Texting");
    expect(stepItem(unit(texting, north.name), "Test text")).toHaveTextContent(
      "The test message has been sent; we are waiting for its delivery result.",
    );
    const brand = stepItem(unit(texting, "Your dealership"), "Brand registration with the carriers");
    expect(brand).toHaveTextContent("Something went wrong at this step. DealerDynamo support can see the details and will follow up.");
    // Never the code itself.
    expect(brand).not.toHaveTextContent("provider-error");
  });

  it("No_step_has_a_control", async () => {
    const { container } = renderPage({
      onboardingRows: [{ track: "SmsBrand", rooftopId: null, step: "campaign", status: "ActionRequired", lastError: "no-numbers" }],
    });
    await channel("Texting");
    await channel("Email");
    // Anything that can be pressed, followed, typed in or focused: only the page's one control, which reads again and changes nothing.
    const controls = [...container.querySelectorAll("a[href],button,input,select,textarea,summary,[tabindex]")];
    expect(controls.map((c) => c.textContent)).toEqual(["Refresh"]);
  });

  it("Steps_of_the_other_account_mode_are_left_out", async () => {
    renderPage({
      channels: [
        { channel: "Sms", accountMode: "DealerOwned", live: false },
        { channel: "Email", accountMode: "Managed", live: false },
      ],
    });
    const texting = await channel("Texting");
    const group = unit(texting, "Your dealership");
    expect(within(group).getAllByText(/./, { selector: "[data-step-name]" }).map((e) => e.textContent)).toEqual([
      "Your Twilio messaging service connected",
      "STOP replies checked",
    ]);
    expect(within(unit(texting, north.name)).getByText("Store's number chosen from your messaging service")).toBeInTheDocument();
    expect(within(texting).queryByText("Business registration with Twilio")).not.toBeInTheDocument();
    // Email stays managed: its own steps.
    expect(within(await channel("Email")).getByText("Your SendGrid account set up by DealerDynamo")).toBeInTheDocument();
    expect(within(await channel("Email")).queryByText("Your SendGrid account connected")).not.toBeInTheDocument();
  });

  it("A_hidden_steps_message_shows_under_the_step_that_stands_for_it", async () => {
    renderPage({
      channels: [
        { channel: "Sms", accountMode: "DealerOwned", live: true },
        { channel: "Email", accountMode: "DealerOwned", live: false },
      ],
      onboardingRows: [
        { track: "SmsBrand", rooftopId: null, step: "campaign", status: "Done", lastError: "campaign-not-approved", adopted: true },
        { track: "SmsBrand", rooftopId: null, step: "messaging-service", status: "Done", adopted: true },
        { track: "EmailGroup", rooftopId: null, step: "subuser", status: "ActionRequired", lastError: "sendgrid-not-connected" },
      ],
    });
    const service = stepItem(unit(await channel("Texting"), "Your dealership"), "Your Twilio messaging service connected");
    expect(service).toHaveTextContent("Done");
    expect(service).toHaveTextContent("The messaging service's campaign is not approved yet.");
    // The hidden step's status is not shown.
    expect(screen.queryByText("Needs attention")).not.toBeInTheDocument();
    expect(stepItem(unit(await channel("Email"), "Your dealership"), "Your SendGrid account connected")).toHaveTextContent(
      "Your SendGrid account is not connected yet.",
    );
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Unknown_step_from_the_server_is_shown_by_its_code_not_dropped", async () => {
    const onboarding = adminOnboarding([north]);
    const store = onboarding.tracks.find((t) => t.track === "SmsRooftop")?.units[0];
    store?.steps.unshift({ step: "carrier-lookup", status: "Done", updatedAt: null, hasProfile: null, adopted: false, reasonCode: null, message: null });
    const live = store?.steps.find((s) => s.step === "live");
    if (live !== undefined) (live as { status: string }).status = "Paused";
    renderPage({ rooftops: [north], onboarding });
    const steps = within(unit(await channel("Texting"), north.name)).getAllByText(/./, { selector: "[data-step-name]" });
    expect(steps.map((s) => s.textContent)).toEqual(["Phone number for the store", "Test text", "Texting live at this store", "carrier-lookup"]);
    expect(stepItem(unit(await channel("Texting"), north.name), "Texting live at this store")).toHaveTextContent("Paused");
  });

  it("Unknown_tracks_and_stores_are_shown_last_by_their_codes", async () => {
    const onboarding = adminOnboarding([north]);
    onboarding.tracks.find((t) => t.track === "SmsRooftop")?.units.push({
      rooftopId: fakeRooftopId(7),
      steps: [{ step: "number", status: "Done", updatedAt: null, hasProfile: null, adopted: false, reasonCode: null, message: null }],
    });
    onboarding.tracks.push({
      track: "VoiceGroup",
      units: [{ rooftopId: null, steps: [{ step: "voice-number", status: "InProgress", updatedAt: null, hasProfile: null, adopted: false, reasonCode: null, message: null }] }],
    });
    renderPage({ rooftops: [north], onboarding });
    const texting = await channel("Texting");
    expect(within(texting).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toEqual(["Your dealership", north.name, "A store not on your list yet"]);
    const other = await channel("Other steps");
    expect(stepItem(unit(other, "VoiceGroup"), "voice-number")).toHaveTextContent("In progress");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Empty_channel_says_not_in_your_contract", async () => {
    renderPage({ entitlements: [period("email.included", "true")] });
    const texting = await channel("Texting");
    expect(within(texting).getByText("Texting is not in your contract, so there is nothing to set up.")).toBeInTheDocument();
    expect(within(texting).queryAllByRole("listitem")).toEqual([]);
    expect(within(await channel("Email")).getAllByRole("listitem").length).toBeGreaterThan(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_contract_period_counts_only_from_its_start", async () => {
    // Texting is in the contract from the day after "now" (the injected clock decides): not yet.
    renderPage({ entitlements: [period("sms.included", "true", null, "2026-12-11T00:00:00Z"), period("email.included", "true")] });
    const texting = await channel("Texting");
    expect(within(texting).getByText("Texting is not in your contract, so there is nothing to set up.")).toBeInTheDocument();
  });

  it("A_store_period_wins_over_the_groups", async () => {
    renderPage({ entitlements: [period("sms.included", "true"), period("sms.included", "false", south.rooftopId), period("email.included", "true")] });
    const texting = await channel("Texting");
    expect(within(unit(texting, south.name)).getByText("Texting is not in your contract for this store.")).toBeInTheDocument();
    expect(within(unit(texting, north.name)).getAllByRole("listitem")).toHaveLength(3);
  });

  it("A_store_without_the_channel_says_so", async () => {
    renderPage({ entitlements: [period("sms.included", "true", north.rooftopId), period("email.included", "true")] });
    const texting = await channel("Texting");
    expect(within(unit(texting, south.name)).getByText("Texting is not in your contract for this store.")).toBeInTheDocument();
    expect(within(unit(texting, south.name)).queryAllByRole("listitem")).toEqual([]);
    expect(within(unit(texting, north.name)).getAllByRole("listitem")).toHaveLength(3);
    expect(within(unit(texting, "Your dealership")).getAllByRole("listitem")).toHaveLength(5);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Contract_that_cannot_be_read_still_shows_the_steps", async () => {
    renderPage({}, "dealer", false, [http.get("/api/admin/entitlements", () => problemResponse(503, "unavailable", "Service unavailable"))]);
    expect(await screen.findByText("We could not check your contract just now, so every step is shown.")).toBeInTheDocument();
    expect(within(await channel("Texting")).getAllByRole("listitem")).toHaveLength(11);
    expect(screen.queryByText(/not in your contract/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Own_domain_steps_show_in_managed_mode_only_once_started", async () => {
    const first = renderPage();
    const email = await channel("Email");
    expect(within(email).queryByRole("heading", { level: 4, name: "Your own domain" })).not.toBeInTheDocument();
    first.unmount();

    renderPage({ onboardingRows: [{ track: "EmailGroupDomain", rooftopId: null, step: "domain-requested", status: "WaitingOnProvider", lastError: "domain-not-verified" }] });
    const started = await channel("Email");
    expect(within(started).getByRole("heading", { level: 4, name: "Your own domain" })).toBeInTheDocument();
    expect(stepItem(started, "Your own domain requested")).toHaveTextContent("Your domain's DNS records are not verified yet. Publish them, then check again.");
  });

  it("Own_domain_steps_always_show_with_the_dealers_own_email_account", async () => {
    renderPage({ channels: [{ channel: "Sms", accountMode: "Managed", live: false }, { channel: "Email", accountMode: "DealerOwned", live: false }] });
    expect(within(await channel("Email")).getByRole("heading", { level: 4, name: "Your own domain" })).toBeInTheDocument();
  });

  it("Refresh_reads_once", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage();
    await channel("Texting");
    expect(reads(fake, "/api/admin/onboarding")).toBe(1);
    const overviewReads = reads(fake, "/api/admin/overview");
    const contractReads = reads(fake, "/api/admin/entitlements");

    const held = fake.hold("GET", "/api/admin/onboarding");
    const refresh = screen.getByRole("button", { name: "Refresh" });
    await user.click(refresh);
    await held.arrived;
    // Busy while the read runs: a second press does nothing.
    expect(refresh).toHaveAttribute("aria-disabled", "true");
    await user.click(refresh);
    held.release();
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    expect(refresh).not.toHaveAttribute("aria-disabled");
    expect(reads(fake, "/api/admin/onboarding")).toBe(2);
    // Only the onboarding answer is read again.
    expect(reads(fake, "/api/admin/overview")).toBe(overviewReads);
    expect(reads(fake, "/api/admin/entitlements")).toBe(contractReads);
    expect(screen.getAllByText("Refreshed")).toHaveLength(1);
  });

  it("Each_press_announces_Refreshed_once", async () => {
    const user = userEvent.setup();
    renderPage();
    await channel("Texting");
    const refresh = screen.getByRole("button", { name: "Refresh" });
    await user.click(refresh);
    const region = await screen.findByText("Refreshed");
    expect(region).toHaveAttribute("aria-live", "polite");
    // The second press: the region is emptied, then filled once, so it is announced once more (and only once).
    const texts: string[] = [];
    const observer = new MutationObserver(() => texts.push(region.textContent));
    observer.observe(region, { childList: true, characterData: true, subtree: true });
    await user.click(refresh);
    await waitFor(() => {
      expect(texts.filter((t) => t !== "")).toEqual(["Refreshed"]);
    });
    await waitFor(() => {
      expect(refresh).not.toHaveAttribute("aria-disabled");
    });
    observer.disconnect();
    expect(texts[0]).toBe("");
    expect(texts.filter((t) => t !== "")).toEqual(["Refreshed"]);
  });

  it("Opening_the_page_reads_once_under_StrictMode", async () => {
    const fake = fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north, south], channels: managed, entitlements: bothIncluded });
    server.use(...fake.handlers);
    renderWithProviders(
      <StrictMode>
        <DealerTestArea tenantId={tenantId}>
          <OnboardingProgressPage now={fixedNow} />
        </DealerTestArea>
      </StrictMode>,
    );
    await channel("Texting");
    expect(reads(fake, "/api/admin/onboarding")).toBe(1);
    expect(reads(fake, "/api/admin/entitlements")).toBe(1);
  });

  it("A_failed_refresh_keeps_the_last_read_and_says_so", async () => {
    const user = userEvent.setup();
    let fail = false;
    renderPage({}, "dealer", false, [http.get("/api/admin/onboarding", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined))]);
    await channel("Texting");
    fail = true;
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByText("Your progress could not be refreshed. What you see is from the last read.")).toBeInTheDocument();
    expect(screen.getByText("Your progress could not be refreshed")).toBeInTheDocument();
    expect(await channel("Texting")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Each_visit_reads_again_in_dealer_mode", async () => {
    const user = userEvent.setup();
    const { fake, queryClient } = renderPage({}, "dealer", true);
    await channel("Texting");
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await waitFor(() => { expect(queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).filter((q) => JSON.stringify(q.queryKey).includes("onboarding"))).toEqual([]); });
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await channel("Texting");
    await waitFor(() => { expect(reads(fake, "/api/admin/onboarding")).toBe(2); });
    // No polling: nothing reads by itself.
    const query = queryClient.getQueryCache().findAll({ queryKey: ["admin"] }).find((q) => JSON.stringify(q.queryKey).includes("onboarding"));
    expect((query?.options as { refetchInterval?: unknown } | undefined)?.refetchInterval).toBe(false);
  });

  it("Viewing_as_the_dealer_keeps_its_read_and_refreshes_with_the_session", async () => {
    const user = userEvent.setup();
    const { fake } = renderPage({}, "viewAs", true);
    await channel("Texting");
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await channel("Texting");
    // Within five minutes the page shows what it read (each read is audited on the server).
    expect(reads(fake, "/api/admin/onboarding")).toBe(1);
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByText("Refreshed")).toBeInTheDocument();
    expect(reads(fake, "/api/admin/onboarding")).toBe(2);
    const onboardingReads = fake.requests.filter((r) => r.path === "/api/admin/onboarding");
    expect(onboardingReads.every((r) => r.tenantHeader === tenantId && r.sessionHeader === fakeSessionId(1))).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_read_says_so_with_Try_again", async () => {
    const user = userEvent.setup();
    let fail = true;
    renderPage({}, "dealer", false, [http.get("/api/admin/onboarding", () => (fail ? problemResponse(503, "unavailable", "Service unavailable") : undefined))]);
    expect(await screen.findByRole("heading", { level: 2, name: "Your onboarding progress could not be loaded" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await channel("Texting")).toBeInTheDocument();
  });

  it("A_refused_read_shows_the_access_wording", async () => {
    renderPage({}, "dealer", false, [http.get("/api/admin/onboarding", () => problemResponse(403, "forbidden", "Forbidden"))]);
    expect(await screen.findByRole("heading", { level: 2, name: "You do not have access to this right now" })).toBeInTheDocument();
  });

  it("Is_the_onboarding_page_of_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north], channels: managed, entitlements: bothIncluded }).handlers);
    const table = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 10, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(paths.admin.onboarding, undefined, { routes: table });
    expect(await screen.findByRole("heading", { level: 1, name: "Onboarding progress" })).toBeInTheDocument();
    expect(await channel("Texting")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
