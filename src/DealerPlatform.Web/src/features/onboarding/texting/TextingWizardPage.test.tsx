import { focusManager } from "@tanstack/react-query";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { HttpResponse } from "msw";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../../app/paths";
import { routes } from "../../../app/routes";
import { fakeAccountServer } from "../../../test/fakeAccount";
import { connection, entitlement, fakeEntitlementId, fakeLimits } from "../../../test/fixtures/limits";
import { fakeOnboarding, type FakeOnboardingOptions, type OnboardingRequest, type StepRowFixture } from "../../../test/fixtures/onboarding";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { DealerLayout } from "../../dealers/DealerLayout";
import { slowPollMs } from "../onboardingStatus";
import { TextingWizardPage } from "./TextingWizardPage";

const tenantId = fakeTenantId(61);
const north = fakeRooftopId(1);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: fakeRooftopId(2), name: "Example South Store" },
];
const texting = [entitlement({ id: fakeEntitlementId(70), key: "sms.included", value: "true" })];
const managed = () => connection("Sms", { config: { subaccountSid: "test-subaccount-1" } });
const at = (minutesAgo: number) => new Date(fakeServerNow.getTime() - minutesAgo * 60_000).toISOString();

function doneUpTo(upTo: string): Pick<FakeOnboardingOptions, "rows" | "profiles" | "connections"> {
  const order = ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"];
  const rows: StepRowFixture[] = order
    .slice(0, order.indexOf(upTo) + 1)
    .map((step) => ({ track: "SmsBrand", step, status: "Done", updatedAt: at(600), providerRef: `test-${step}` }));
  return { rows, profiles: [null], connections: [managed()] };
}
const withRow = (options: Pick<FakeOnboardingOptions, "rows" | "profiles" | "connections">, ...rows: StepRowFixture[]) => ({
  ...options,
  rows: [...(options.rows ?? []), ...rows],
});

interface OpenOptions {
  step?: string;
  dealer?: Partial<TenantDetail>;
}

async function open(options: Partial<FakeOnboardingOptions> = {}, { step, dealer = {} }: OpenOptions = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeLimits(tenantId).handlers);
  server.use(
    ...fakeDealer(
      tenantDetail({ id: tenantId, name: "Cedar Fictional Motors", rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })), ...dealer }),
    ).handlers,
  );
  const fake = fakeOnboarding(tenantId, { rooftops, entitlements: texting, brandName: "Cedar Fictional Motors LLC", ...options });
  server.use(...fake.handlers);
  const app = renderApp(paths.dealerTexting(tenantId, step === undefined ? undefined : { step }), undefined, {
    routes: withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
      `${routePatterns.dealer}/texting`,
      <TextingWizardPage now={() => fakeServerNow} />,
    ),
  });
  await screen.findByRole("heading", { level: 1, name: "Cedar Fictional Motors" });
  return { app, fake, user: userEvent.setup() };
}

const rail = async () => screen.findByRole("navigation", { name: "Texting setup steps" });
const railButton = (name: RegExp) => within(screen.getByRole("navigation", { name: "Texting setup steps" })).getByRole("button", { name });
const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const next = () => within(panel()).getByRole("button", { name: /^Next:/ });
const posts = (fake: { requests: OnboardingRequest[] }, path: string) => fake.requests.filter((r) => r.method !== "GET" && r.path === path);

async function go(user: UserEvent, name: RegExp) {
  await user.click(railButton(name));
  await waitFor(() => {
    expect(railButton(name)).toHaveAttribute("aria-current", "step");
  });
  return panel();
}

async function confirmIn(user: UserEvent, title: string | RegExp, button: string) {
  const dialog = await screen.findByRole("dialog", { name: title });
  await user.click(within(dialog).getByRole("button", { name: button }));
  await waitFor(() => {
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
  return dialog;
}

afterEach(() => {
  vi.useRealTimers();
  focusManager.setFocused(undefined);
});

describe("TextingWizardPage", () => {
  it("Texting_not_in_contract_links_to_limits", async () => {
    await open({ entitlements: [] });
    expect(await screen.findByText("Texting is not in this dealer's contract, so there is nothing to set up yet.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Add texting in Contract limits" })).toHaveAttribute("href", paths.dealerLimits(tenantId));
    expect(screen.queryByRole("navigation", { name: "Texting setup steps" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Texting_for_one_store_only_still_shows_the_wizard", async () => {
    await open({ entitlements: [entitlement({ id: fakeEntitlementId(71), key: "sms.included", value: "true", rooftopId: north })] });
    expect(await rail()).toBeInTheDocument();
  });

  it("Dealer_owned_texting_shows_the_bring_your_own_steps_and_no_managed_ones", async () => {
    const { fake } = await open({ connections: [connection("Sms", { ownership: "Dealer", status: "Draft", secretVersion: 0, config: { accountSid: "TestAccount0001" } })] });
    expect(await screen.findByRole("heading", { level: 3, name: "Step 2: Keys" })).toBeInTheDocument();
    expect(railButton(/^1\. Twilio account, Done$/)).toBeInTheDocument();
    expect(screen.queryByText(/Register business/)).not.toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Selects_the_first_incomplete_step_and_keeps_it_in_the_url", async () => {
    const { app, user } = await open(doneUpTo("business-profile"));
    await rail();
    expect(await screen.findByRole("heading", { level: 3, name: "Step 4: Register brand" })).toBeInTheDocument();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "brand" }));
    });
    expect(railButton(/^1\. Business details, Done$/)).toBeInTheDocument();
    expect(railButton(/^2\. Twilio account, Done$/)).toBeInTheDocument();
    await go(user, /^5\. Campaign/);
    expect(app.location()).toBe(paths.dealerTexting(tenantId, { step: "campaign" }));
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Business_details_save_and_conflict_keeps_input", async () => {
    const { fake, user } = await open({}, { step: "business-details" });
    await rail();
    const box = panel();
    expect(within(box).getByText(/Saved details are never shown again/)).toBeInTheDocument();
    expect(within(box).getByRole("textbox", { name: /Tax ID/ })).toHaveAttribute("autocomplete", "off");
    expect(await axe(document.body)).toHaveNoViolations();
    // The form's own rules first.
    await user.click(within(box).getByRole("button", { name: "Save business details" }));
    expect(await within(box).findByText("Enter the legal name.")).toBeInTheDocument();
    expect(within(box).getByRole("textbox", { name: /Legal name/ })).toHaveFocus();

    const fill = async () => {
      await user.type(within(box).getByRole("textbox", { name: /Legal name/ }), "Cedar Fictional Motors LLC");
      await user.type(within(box).getByRole("textbox", { name: /Tax ID/ }), "00-0000000");
      await user.type(within(box).getByRole("textbox", { name: /Street address/ }), "1 Example Way");
      await user.type(within(box).getByRole("textbox", { name: /City/ }), "Exampleville");
      await user.selectOptions(within(box).getByRole("combobox", { name: /State/ }), "NY");
      await user.type(within(box).getByRole("textbox", { name: /ZIP code/ }), "00000");
      await user.type(within(box).getByRole("textbox", { name: /first name/ }), "Example");
      await user.type(within(box).getByRole("textbox", { name: /last name/ }), "Person");
      await user.type(within(box).getByRole("textbox", { name: /email/ }), "person@example.com");
      await user.type(within(box).getByRole("textbox", { name: /phone/ }), "+15550100001");
    };
    await fill();
    // Another operator saves details meanwhile: the server answers 428 (a profile now exists and no If-Match was sent).
    fake.saveProfile(null);
    await user.click(within(box).getByRole("button", { name: "Save business details" }));
    expect(await within(panel()).findByText(/Someone saved business details for Cedar Fictional Motors after you opened this form/)).toBeInTheDocument();
    expect(posts(fake, "business-profile").at(-1)?.ifMatch).toBeNull();
    expect(within(panel()).getByRole("textbox", { name: /Tax ID/ })).toHaveValue("00-0000000");
    // Reload: the re-read shows a saved profile, and the form stays open with everything typed.
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(await within(panel()).findByText("Business details were saved by someone else. Saving now replaces them with what you typed.")).toBeInTheDocument();
    expect(within(panel()).getByRole("textbox", { name: /Tax ID/ })).toHaveValue("00-0000000");
    expect(within(panel()).getByRole("textbox", { name: /Legal name/ })).toHaveValue("Cedar Fictional Motors LLC");
    expect(within(panel()).getByRole("button", { name: "Cancel" })).toBeInTheDocument();
    const otherVersion = fake.overview().tracks[0]?.units[0]?.steps[0]?.profileRowVersion;
    expect(otherVersion).toBeTruthy();

    await user.click(within(panel()).getByRole("button", { name: "Save business details" }));
    const summary = await within(panel()).findByText("Business details saved.");
    expect(within(panel()).getByText("Tax ID: entered")).toBeInTheDocument();
    expect(panel()).not.toHaveTextContent("00-0000000");
    const write = posts(fake, "business-profile").at(-1);
    expect(write?.ifMatch).toBe(`"${otherVersion ?? ""}"`);
    expect(write?.body).toEqual({
      rooftopId: null,
      legalName: "Cedar Fictional Motors LLC",
      ein: "00-0000000",
      address: { street: "1 Example Way", city: "Exampleville", state: "NY", postalCode: "00000" },
      contact: { firstName: "Example", lastName: "Person", email: "person@example.com", phone: "+15550100001" },
    });
    await waitFor(() => {
      expect(summary.closest("[tabindex]")).toHaveFocus();
    });
    await waitFor(() => {
      expect(railButton(/^1\. Business details, Done$/)).toBeInTheDocument();
    });
    expect(within(panel()).getByText(/^Business details are saved/)).toBeInTheDocument();

    // Replacing: an empty form, the saved version sent, a 412 keeps the input.
    await user.click(within(panel()).getByRole("button", { name: "Replace business details" }));
    expect(within(panel()).getByRole("textbox", { name: /Legal name/ })).toHaveValue("");
    const version = fake.overview().tracks[0]?.units[0]?.steps[0]?.profileRowVersion;
    fake.answerWith("business-profile", () => problemResponse(412, "precondition-failed", "The resource was changed by someone else."));
    await fill();
    await user.click(within(panel()).getByRole("button", { name: "Save business details" }));
    expect(await within(panel()).findByText(/after you opened this form, so nothing was saved/)).toBeInTheDocument();
    expect(posts(fake, "business-profile").at(-1)?.ifMatch).toBe(`"${version ?? ""}"`);
    expect(within(panel()).getByRole("textbox", { name: /Legal name/ })).toHaveValue("Cedar Fictional Motors LLC");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Business_details_form_stays_open_while_a_background_read_finds_a_saved_profile", async () => {
    const { fake, user } = await open({}, { step: "business-details" });
    await rail();
    await user.type(within(panel()).getByRole("textbox", { name: /Legal name/ }), "Cedar Fictional Motors LLC");
    await user.type(within(panel()).getByRole("textbox", { name: /Tax ID/ }), "00-0000000");
    const reads = fake.requests.filter((r) => r.method === "GET").length;
    fake.saveProfile(null);
    act(() => {
      focusManager.setFocused(false);
      focusManager.setFocused(true);
    });
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.method === "GET").length).toBeGreaterThan(reads);
    });
    await waitFor(() => {
      expect(railButton(/^1\. Business details, Done$/)).toBeInTheDocument();
    });
    expect(within(panel()).getByRole("textbox", { name: /Legal name/ })).toHaveValue("Cedar Fictional Motors LLC");
    expect(within(panel()).getByRole("textbox", { name: /Tax ID/ })).toHaveValue("00-0000000");
    await user.type(within(panel()).getByRole("textbox", { name: /Legal name/ }), " Two");
    expect(within(panel()).getByRole("textbox", { name: /Legal name/ })).toHaveValue("Cedar Fictional Motors LLC Two");
  });

  it("Business_details_are_locked_while_waiting_or_approved", async () => {
    const options = withRow({ profiles: [null], connections: [managed()] }, { track: "SmsBrand", step: "business-profile", status: "WaitingOnProvider" });
    await open(options, { step: "business-details" });
    await rail();
    expect(within(panel()).getByText(/Twilio is reviewing these business details/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Replace business details" })).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("textbox")).not.toBeInTheDocument();
  });

  it("Twilio_account_is_created_after_a_confirmation", async () => {
    const { fake, user } = await open({ profiles: [null] }, { step: "subaccount" });
    await rail();
    await user.click(within(panel()).getByRole("button", { name: "Create the Twilio account" }));
    const dialog = await screen.findByRole("dialog", { name: "Create a Twilio account for Cedar Fictional Motors?" });
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog).getByRole("button", { name: "Create the account" }));
    expect(await within(panel()).findByText("The Twilio account was created.")).toBeInTheDocument();
    expect(posts(fake, "sms/subaccount").map((r) => r.body)).toEqual([{ rooftopId: null }]);
    expect(railButton(/^2\. Twilio account, Done$/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Create the Twilio account" })).not.toBeInTheDocument();
  });

  it("Twilio_account_made_meanwhile_by_someone_else_is_not_made_again", async () => {
    const { fake, user } = await open({ profiles: [null] }, { step: "subaccount" });
    await rail();
    // Another operator creates it behind the page's back.
    fake.connections().push(managed());
    await user.click(within(panel()).getByRole("button", { name: "Create the Twilio account" }));
    await confirmIn(user, "Create a Twilio account for Cedar Fictional Motors?", "Create the account");
    await waitFor(() => {
      expect(railButton(/^2\. Twilio account, Done$/)).toBeInTheDocument();
    });
    expect(posts(fake, "sms/subaccount")).toEqual([]);
  });

  it("Twilio_account_is_not_made_when_the_connections_cannot_be_read_first", async () => {
    // Final review O-I1: the read just before creating fails, so whether someone else made it meanwhile cannot be told.
    const { fake, user } = await open({ profiles: [null] }, { step: "subaccount" });
    await rail();
    fake.answerWith("connections-list", () => problemResponse(503, "unavailable", "The service is unavailable."));
    await user.click(within(panel()).getByRole("button", { name: "Create the Twilio account" }));
    await confirmIn(user, "Create a Twilio account for Cedar Fictional Motors?", "Create the account");
    expect(await within(panel()).findByText("The dealer's connections could not be read, so nothing was created.")).toBeInTheDocument();
    expect(posts(fake, "sms/subaccount")).toEqual([]);
  });

  it("Twilio_account_is_not_made_when_its_connections_read_is_cancelled_by_leaving", async () => {
    // Narrow patch: the dealer's page is left while the connections are read before creating; a cancelled read is not a read.
    const { fake, user } = await open({ profiles: [null] }, { step: "subaccount" });
    await rail();
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let held = false;
    fake.answerWith("connections-list", async () => {
      held = true;
      await gate;
      return HttpResponse.json(fake.connections());
    });
    await user.click(within(panel()).getByRole("button", { name: "Create the Twilio account" }));
    await user.click(within(await screen.findByRole("dialog", { name: "Create a Twilio account for Cedar Fictional Motors?" })).getByRole("button", { name: "Create the account" }));
    await vi.waitFor(() => {
      expect(held).toBe(true);
    });
    // Away to the dealer list (nothing there watches the connections). The dialog is modal: followed as Back would.
    const toList = document.querySelector<HTMLAnchorElement>(`a[href="${paths.dealers}"]`);
    if (toList === null) throw new Error("No link to the dealer list");
    fireEvent.click(toList);
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    fake.answerWith("connections-list", undefined);
    release();
    await appSettled();
    expect(posts(fake, "sms/subaccount")).toEqual([]);
  });

  it("Register_business_sends_the_type_and_no_new_details", async () => {
    const { fake, user } = await open({ profiles: [null], connections: [managed()] }, { step: "business-profile" });
    await rail();
    await user.selectOptions(within(panel()).getByRole("combobox", { name: "Business type" }), "Corporation");
    await user.click(within(panel()).getByRole("button", { name: "Send for review" }));
    await confirmIn(user, "Send the business details of Cedar Fictional Motors to Twilio?", "Send for review");
    expect(posts(fake, "sms/business-profile").map((r) => r.body)).toEqual([{ rooftopId: null, businessType: "Corporation", address: null, contact: null }]);
    await waitFor(() => {
      expect(railButton(/^3\. Register business, Waiting$/)).toBeInTheDocument();
    });
    expect(within(panel()).queryByRole("combobox", { name: "Business type" })).not.toBeInTheDocument();
  });

  it("Register_brand_asks_a_public_company_for_its_listing", async () => {
    const { fake, user } = await open(doneUpTo("business-profile"), { step: "brand" });
    await rail();
    await user.selectOptions(within(panel()).getByRole("combobox", { name: "Company type" }), "public");
    await user.click(within(panel()).getByRole("button", { name: "Register the brand" }));
    expect(await within(panel()).findByText("Enter the stock exchange.")).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    await user.type(within(panel()).getByRole("textbox", { name: /Stock exchange/ }), "NASDAQ");
    await user.type(within(panel()).getByRole("textbox", { name: /Stock ticker/ }), "EXMP");
    await user.click(within(panel()).getByRole("button", { name: "Register the brand" }));
    const dialog = await screen.findByRole("dialog", { name: "Register the brand of Cedar Fictional Motors with the carriers?" });
    expect(within(dialog).getByText("Twilio charges for this. It cannot be withdrawn here.")).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: "Register the brand" }));
    await waitFor(() => {
      expect(posts(fake, "sms/brand").map((r) => r.body)).toEqual([{ rooftopId: null, companyType: "public", stockExchange: "NASDAQ", stockTicker: "EXMP" }]);
    });
  });

  it("Campaign_shows_the_wording_and_sends_the_use_case_and_samples", async () => {
    const { fake, user } = await open(doneUpTo("brand"), { step: "campaign" });
    await rail();
    expect(await within(panel()).findByRole("heading", { level: 4, name: "The wording that will be registered" })).toBeInTheDocument();
    expect(within(panel()).getByText("Cedar Fictional Motors LLC collects SMS consent directly from its own customers.")).toBeInTheDocument();
    expect(within(panel()).getByRole("link", { name: "See the approved lead sources in Settings" })).toHaveAttribute("href", paths.dealerSettings(tenantId));
    expect(await axe(document.body)).toHaveNoViolations();
    await user.selectOptions(within(panel()).getByRole("combobox", { name: /What the dealer will text about/ }), "MIXED");
    await user.type(within(panel()).getByRole("textbox", { name: /Sample message 1/ }), "Your car is ready for pickup.");
    await user.type(within(panel()).getByRole("textbox", { name: /Sample message 2/ }), "Cedar Fictional Motors LLC: your service is due.");
    await user.click(within(panel()).getByRole("button", { name: "Add a sample message" }));
    await user.click(within(panel()).getByRole("button", { name: "Remove sample 3" }));
    await user.click(within(panel()).getByRole("button", { name: "Submit the campaign" }));
    await confirmIn(user, "Submit the campaign of Cedar Fictional Motors to the carriers?", "Submit the campaign");
    // The server refuses a sample without the business name.
    expect(await within(panel()).findByText("Every sample message must contain the business name exactly as registered.")).toBeInTheDocument();
    const box = panel();
    await user.clear(within(box).getByRole("textbox", { name: /Sample message 1/ }));
    await user.type(within(box).getByRole("textbox", { name: /Sample message 1/ }), "Cedar Fictional Motors LLC: your car is ready.");
    await user.click(within(box).getByRole("button", { name: "Submit the campaign" }));
    await confirmIn(user, /Submit the campaign/, "Submit the campaign");
    expect(posts(fake, "sms/campaign").at(-1)?.body).toEqual({
      rooftopId: null,
      useCase: "MIXED",
      sampleMessages: ["Cedar Fictional Motors LLC: your car is ready.", "Cedar Fictional Motors LLC: your service is due."],
    });
    await waitFor(() => {
      expect(railButton(/^5\. Campaign, Waiting$/)).toBeInTheDocument();
    });
    expect(within(panel()).getByRole("heading", { level: 4, name: /^Today's wording/ })).toBeInTheDocument();
  });

  it("Campaign_throughput_is_changed_with_the_campaign_steps_version", async () => {
    const { fake, user } = await open(withRow(doneUpTo("brand"), { track: "SmsBrand", step: "campaign", status: "WaitingOnProvider" }), { step: "campaign" });
    await rail();
    expect(within(panel()).getByText("60 texts a minute (the default, until the carrier reports a rate).")).toBeInTheDocument();
    const version = fake.overview().tracks[0]?.units[0]?.steps.find((s) => s.step === "campaign")?.rowVersion;
    await user.click(within(panel()).getByRole("button", { name: "Change throughput" }));
    const rate = within(panel()).getByRole("textbox", { name: /Texts a minute/ });
    await user.clear(rate);
    await user.type(rate, "7000");
    await user.click(within(panel()).getByRole("button", { name: "Save throughput" }));
    expect(await within(panel()).findByText("Enter a whole number from 1 to 6,000.")).toBeInTheDocument();
    await user.clear(rate);
    await user.type(rate, "120");
    await user.click(within(panel()).getByRole("button", { name: "Save throughput" }));
    expect(await within(panel()).findByText("120 texts a minute. The dealer's text campaigns are sent at this pace.")).toBeInTheDocument();
    const write = posts(fake, "sms/campaign/throughput").at(-1);
    expect(write?.ifMatch).toBe(`"${version ?? ""}"`);
    expect(write?.body).toEqual({ rooftopId: null, throughputPerMinute: 120 });
  });

  it("Campaign_throughput_form_returns_focus_reloads_a_newer_version_and_maps_field_errors", async () => {
    const { fake, user } = await open(withRow(doneUpTo("brand"), { track: "SmsBrand", step: "campaign", status: "WaitingOnProvider" }), { step: "campaign" });
    await rail();
    // Cancel: focus back on "Change throughput".
    await user.click(within(panel()).getByRole("button", { name: "Change throughput" }));
    await user.click(within(panel()).getByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(within(panel()).getByRole("button", { name: "Change throughput" })).toHaveFocus();
    });
    await user.click(within(panel()).getByRole("button", { name: "Change throughput" }));
    const rate = () => within(panel()).getByRole("textbox", { name: /Texts a minute/ });
    await user.clear(rate());
    await user.type(rate(), "90");
    await user.type(within(panel()).getByRole("textbox", { name: /Reason/ }), "Carrier raised the rate");
    // The server's field refusals land on their fields.
    fake.answerWith("sms/campaign/throughput", () =>
      problemResponse(400, "validation-failed", "The request is not valid.", { errors: { throughputPerMinute: "Must be a whole number from 1 to 6000." } }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Save throughput" }));
    expect(await within(panel()).findByText("Enter a whole number from 1 to 6,000.")).toBeInTheDocument();
    fake.answerWith("sms/campaign/throughput", undefined);
    // Someone changes the campaign meanwhile: 412, Reload pins the newer version and keeps what was typed.
    fake.setStep({ track: "SmsBrand", step: "campaign", status: "WaitingOnProvider" });
    await user.click(within(panel()).getByRole("button", { name: "Save throughput" }));
    expect(await within(panel()).findByText(/Someone changed the campaign after you opened this form, so nothing was saved\./)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(await within(panel()).findByText(/^The campaign was read again: its throughput is now 60 texts a minute/)).toBeInTheDocument();
    expect(rate()).toHaveValue("90");
    expect(within(panel()).getByRole("textbox", { name: /Reason/ })).toHaveValue("Carrier raised the rate");
    const version = fake.overview().tracks[0]?.units[0]?.steps.find((s) => s.step === "campaign")?.rowVersion;
    await user.click(within(panel()).getByRole("button", { name: "Save throughput" }));
    // Saved: said once, and focus back on "Change throughput".
    expect(await within(panel()).findByText("Throughput saved.")).toBeInTheDocument();
    expect(within(panel()).getAllByText("Throughput saved.")).toHaveLength(1);
    await waitFor(() => {
      expect(within(panel()).getByRole("button", { name: "Change throughput" })).toHaveFocus();
    });
    const write = posts(fake, "sms/campaign/throughput").at(-1);
    expect(write?.ifMatch).toBe(`"${version ?? ""}"`);
    expect(write?.body).toEqual({ rooftopId: null, throughputPerMinute: 90, reason: "Carrier raised the rate" });
  });

  it("Register_business_on_a_closed_dealer_shows_no_business_type", async () => {
    await open({ profiles: [null], connections: [managed()] }, { step: "business-profile", dealer: { status: "Closed" } });
    await rail();
    expect(within(panel()).queryByRole("combobox", { name: "Business type" })).not.toBeInTheDocument();
    expect(within(panel()).queryByText(/^Business type:/)).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Send for review" })).not.toBeInTheDocument();
  });

  it("Messaging_service_runs_again_only_after_webhook_update_failed", async () => {
    const { fake, user } = await open(withRow(doneUpTo("campaign"), { track: "SmsBrand", step: "messaging-service", status: "Done" }), {
      step: "messaging-service",
    });
    await rail();
    expect(within(panel()).queryByRole("button", { name: /Run again|Set up/ })).not.toBeInTheDocument();
    fake.setStep({ track: "SmsBrand", step: "messaging-service", status: "Done", lastError: "webhook-update-failed" });
    act(() => {
      focusManager.setFocused(false);
    });
    act(() => {
      focusManager.setFocused(true);
    });
    await user.click(await within(panel()).findByRole("button", { name: "Run again" }));
    await confirmIn(user, "Run the messaging service step again?", "Run again");
    // A deliberate re-run: sent without the "already under way" check.
    expect(posts(fake, "sms/messaging-service")).toHaveLength(1);
  });

  it("Next_is_disabled_until_the_server_says_done", async () => {
    const { user } = await open(doneUpTo("business-profile"), { step: "messaging-service" });
    await rail();
    expect(next()).toBeDisabled();
    expect(next()).toHaveAccessibleName("Next: Carrier opt-out");
    await go(user, /^3\. Register business/);
    expect(next()).toBeEnabled();
    await user.click(next());
    const heading = await screen.findByRole("heading", { level: 3, name: "Step 4: Register brand" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("Failed_step_shows_reason_and_remedy_and_blocks_next", async () => {
    await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "ActionRequired", lastError: "brand-failed:30794" }), {
      step: "brand",
    });
    await rail();
    expect(within(panel()).getByText("The carriers' registry rejected the brand.")).toBeInTheDocument();
    expect(within(panel()).getByText("Provider's code: 30794")).toBeInTheDocument();
    expect(within(panel()).getByRole("combobox", { name: "Company type" })).toBeInTheDocument();
    expect(next()).toBeDisabled();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Provisioned_steps_have_no_mark_done_control", async () => {
    const { user } = await open(doneUpTo("business-profile"));
    await rail();
    for (const name of [/^1\. Business details/, /^2\. Twilio account/, /^3\. Register business/, /^4\. Register brand/, /^5\. Campaign/, /^6\. Messaging service/]) {
      const box = await go(user, name);
      expect(within(box).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
    }
    // Carrier opt-out is a manual step: until the steps before it are done it says why it cannot be marked done yet.
    const optOut = await go(user, /^7\. Carrier opt-out/);
    expect(within(optOut).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
    expect(within(optOut).getByText('Finish "Register brand" first.')).toBeInTheDocument();
  });

  it("Carrier_opt_out_can_be_marked_done_once_the_steps_before_it_are", async () => {
    await open(doneUpTo("messaging-service"), { step: "carrier-optout" });
    await rail();
    expect(within(panel()).getByRole("button", { name: "Mark as done" })).toBeInTheDocument();
  });

  it("Waiting_step_polls_and_offers_refresh_now", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const { fake, user } = await open(withRow(doneUpTo("business-profile"), { track: "SmsBrand", step: "brand", status: "WaitingOnProvider", updatedAt: at(90) }), {
      step: "brand",
    });
    await rail();
    expect(within(panel()).getByText("This page last refreshed at 10 Dec 2026, 10:00 AM EST.")).toBeInTheDocument();
    const reads = fake.reads();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(slowPollMs);
    });
    await vi.waitFor(() => {
      expect(fake.reads()).toBe(reads + 1);
    });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    await vi.waitFor(() => {
      expect(fake.reads()).toBe(reads + 2);
    });
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);
  });

  it("Manual_step_can_be_marked_done_with_confirmation", async () => {
    const { fake, user } = await open(doneUpTo("messaging-service"), { step: "carrier-optout" });
    await rail();
    const box = panel();
    expect(within(box).getByText(/subaccount test-subaccount-1 under our ISV parent account/)).toBeInTheDocument();
    expect(within(box).getByRole("button", { name: "Copy the request" })).toBeInTheDocument();
    expect(within(box).getByText(/The connection's setting now: the CRM answers STOP\./)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(box).getByRole("button", { name: "Mark as done" }));
    const dialog = await screen.findByRole("dialog", { name: "Mark carrier opt-out as done?" });
    expect(within(dialog).getByText(/Give the Twilio Support ticket number/)).toBeInTheDocument();
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Twilio Support ticket 00000");
    await user.click(within(dialog).getByRole("button", { name: "Mark as done" }));
    await waitFor(() => {
      expect(railButton(/^7\. Carrier opt-out, Done$/)).toBeInTheDocument();
    });
    expect(posts(fake, "sms-brand/carrier-optout").map((r) => r.body)).toEqual([{ rooftopId: null, status: "Done", reason: "Twilio Support ticket 00000" }]);
  });

  it("Closed_dealer_is_read_only", async () => {
    const { user } = await open(doneUpTo("business-profile"), { step: "brand", dealer: { status: "Closed" } });
    await rail();
    expect(screen.getByText("This dealer is closed, so nothing on this tab can be changed.")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Register the brand" })).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("combobox")).not.toBeInTheDocument();
    const details = await go(user, /^1\. Business details/);
    expect(within(details).queryByRole("button", { name: "Replace business details" })).not.toBeInTheDocument();
    expect(within(details).queryByRole("textbox")).not.toBeInTheDocument();
    expect(within(await go(user, /^7\. Carrier opt-out/)).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Copy the request" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
