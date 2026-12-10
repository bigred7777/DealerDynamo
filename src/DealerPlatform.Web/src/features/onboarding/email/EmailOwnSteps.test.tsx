import { screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { HttpResponse } from "msw";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../../app/paths";
import { routes } from "../../../app/routes";
import { fakeAccountServer, fakeOperatorId } from "../../../test/fakeAccount";
import { connection, entitlement, fakeEntitlementId, fakeLimits } from "../../../test/fixtures/limits";
import {
  fakeOnboarding,
  fakeWebhookHost,
  type FakeOnboardingOptions,
  type OnboardingRequest,
  type SendGridAccountFixture,
  type StepRowFixture,
} from "../../../test/fixtures/onboarding";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { DealerLayout } from "../../dealers/DealerLayout";
import { onboardingKey } from "../useOnboarding";
import { EmailWizardPage } from "./EmailWizardPage";

// Bring-your-own SendGrid (Task 15). Every key, id, domain and address here is made up and does not look like a real credential.
const tenantId = fakeTenantId(65);
const north = fakeRooftopId(1);
const south = fakeRooftopId(2);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: south, name: "Example South Store" },
];
const goodKey = "not-a-real-key-1";
const badKey = "not-a-real-key-9";
const customer = "someone@example.com";
const contract = [
  entitlement({ id: fakeEntitlementId(90), key: "email.included", value: "true" }),
  entitlement({ id: fakeEntitlementId(91), key: "email.dealerOwnedAccount", value: "true" }),
];
const draft = (overrides: Parameters<typeof connection>[1] = {}) =>
  connection("Email", { ownership: "Dealer", status: "Draft", secretVersion: 0, config: { region: "Global" }, ...overrides });
const active = (overrides: Parameters<typeof connection>[1] = {}) =>
  connection("Email", {
    ownership: "Dealer",
    status: "Active",
    secretVersion: 1,
    secretHint: "ey-1",
    secretSetAt: "2026-12-09T12:00:00Z",
    secretSetBy: fakeOperatorId,
    lastVerifiedAt: "2026-12-09T12:00:00Z",
    config: { region: "Global", verifiedAccountRef: "1000001" },
    ...overrides,
  });
const connectedRows = (lastError: string | null = null, status: StepRowFixture["status"] = "Done"): StepRowFixture[] => [
  { track: "EmailGroup", step: "subuser", status: "Done", adopted: true, providerRef: "1000001" },
  { track: "EmailGroup", step: "subdomain", status, adopted: true, providerRef: "test-webhook-1", lastError },
];
const storeDomain = (rooftopId: string, name: string): StepRowFixture[] =>
  (["domain-requested", "domain-verified", "live"] as const).map((step) => ({
    track: "EmailRooftopDomain",
    rooftopId,
    step,
    status: "Done",
    ...(step === "domain-requested" ? { providerRef: name } : {}),
  }));
const account = (overrides: Partial<SendGridAccountFixture> = {}): SendGridAccountFixture => ({ userId: "1000001", maxWebhooks: 2, webhooks: [], ...overrides });

async function open(options: Partial<FakeOnboardingOptions> = {}, { step, store, dealer = {} }: { step?: string; store?: string; dealer?: Partial<TenantDetail> } = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeLimits(tenantId).handlers);
  server.use(
    ...fakeDealer(
      tenantDetail({ id: tenantId, name: "Cedar Fictional Motors", rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })), ...dealer }),
    ).handlers,
  );
  const fake = fakeOnboarding(tenantId, { rooftops, entitlements: contract, emailCustomers: [customer], sendGridAccounts: { [goodKey]: account() }, ...options });
  server.use(...fake.handlers);
  const view = step === undefined && store === undefined ? undefined : { ...(step === undefined ? {} : { step }), ...(store === undefined ? {} : { store }) };
  const app = renderApp(paths.dealerEmail(tenantId, view), undefined, {
    routes: withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
      `${routePatterns.dealer}/email`,
      <EmailWizardPage now={() => fakeServerNow} />,
    ),
  });
  await screen.findByRole("heading", { level: 1, name: "Cedar Fictional Motors" });
  await screen.findByRole("region", { name: /^Step \d+:/ });
  return { app, fake, user: userEvent.setup() };
}

const rail = () => screen.getByRole("navigation", { name: "Email setup steps" });
const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const dialog = () => screen.getByRole("dialog");
const writes = (fake: { requests: OnboardingRequest[] }, path: string) => fake.requests.filter((r) => r.method !== "GET" && r.path === path);
const toast = async (text: string) => within(await screen.findByRole("region", { name: "Notifications" })).findByText(text);

async function typeKey(user: UserEvent, key: string) {
  await user.type(within(panel()).getByLabelText(/^API key/), key);
  await user.click(within(panel()).getByRole("button", { name: "Check and save the keys" }));
}

afterEach(() => {
  vi.restoreAllMocks();
  localStorage.clear();
  sessionStorage.clear();
});

describe("Bring-your-own email", () => {
  it("Dealer_owned_steps_and_go_live_checklist", async () => {
    await open();
    expect(screen.getByRole("heading", { level: 3, name: "Step 1: SendGrid account" })).toBeInTheDocument();
    expect(within(rail()).getAllByRole("button").map((b) => b.textContent)).toEqual([
      expect.stringContaining("SendGrid account"),
      expect.stringContaining("Keys"),
      expect.stringContaining("Connect account"),
      expect.stringContaining("Request the dealer's domain"),
      expect.stringContaining("Verify the dealer's domain"),
      expect.stringContaining("Dealer's domain in use"),
      expect.stringContaining("Test email"),
      expect.stringContaining("Go live"),
    ]);
    expect(within(rail()).getByText(/Own domain \(at least one is needed\)/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Go_live_checklist_states_each_condition_and_waits_for_them", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com")];
    await open({ connections: [active()], rows }, { step: "live" });
    expect(within(panel()).getByText("The dealer's SendGrid account is connected: Done")).toBeInTheDocument();
    expect(within(panel()).getByText(/A verified domain of the dealer's own: Done for Example North Store\./)).toBeInTheDocument();
    expect(within(panel()).getByText("The test email was delivered: Not yet: send the test email and wait until it is delivered.")).toBeInTheDocument();
    expect(within(panel()).getByText("Staff signed off email for the group: Not yet: this step.")).toBeInTheDocument();
    expect(within(panel()).getByText("Wait until the test email is delivered.")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Go_live_is_offered_once_the_conditions_hold", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com"), { track: "EmailGroup", step: "test-send", status: "Done" }] as StepRowFixture[];
    const { user } = await open({ connections: [active()], rows }, { step: "live" });
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    expect(within(dialog()).getByText("Stores without a domain of their own or the dealer's still send nothing.")).toBeInTheDocument();
  });

  it("Store_without_own_domain_is_listed_not_live", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com"), { track: "EmailGroup", step: "test-send", status: "Done" }, { track: "EmailGroup", step: "live", status: "Done" }] as StepRowFixture[];
    await open({ connections: [active()], rows }, { step: "live" });
    expect(within(panel()).getByText("Example North Store: Live")).toBeInTheDocument();
    expect(within(panel()).getByText("Example South Store: Not live: needs its own domain")).toBeInTheDocument();
  });

  it("Taking_email_out_of_live_stops_every_store_in_this_mode", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com"), { track: "EmailGroup", step: "test-send", status: "Done" }, { track: "EmailGroup", step: "live", status: "Done" }] as StepRowFixture[];
    const { fake, user } = await open({ connections: [active()], rows }, { step: "live" });
    await user.click(within(panel()).getByRole("button", { name: "Take email out of live" }));
    expect(within(dialog()).getByText("Every store of Cedar Fictional Motors stops sending email at once.")).toBeInTheDocument();
    expect(within(dialog()).getByText(/Single emails from these stores that fall due while email is out of live .* are not sent,\s+not even later\./)).toBeInTheDocument();
    expect(within(dialog()).getByText(/pauses, and carries on if email is put live again within 24 hours; after that its remaining\s+customers are skipped/)).toBeInTheDocument();
    await user.type(within(dialog()).getByRole("textbox", { name: /Reason/ }), "Dealer asked to pause email");
    await user.click(within(dialog()).getByRole("button", { name: "Take out of live" }));
    expect(await toast("Email was taken out of live.")).toBeInTheDocument();
    expect(await within(panel()).findByText("Example North Store: Not live yet: waiting for staff sign-off")).toBeInTheDocument();
    expect(writes(fake, "email-group/live").map((r) => r.body)).toEqual([{ rooftopId: null, status: "ActionRequired", reason: "Dealer asked to pause email" }]);
  });

  it("Go_live_refusal_from_the_server_is_shown", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com"), { track: "EmailGroup", step: "test-send", status: "Done" }] as StepRowFixture[];
    const { fake, user } = await open({ connections: [active()], rows }, { step: "live" });
    fake.answerWith("step", () => problemResponse(409, "provisioning-failed", "The group has no domain of its own live yet.", { reasonCode: "own-domain-required" }));
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    await user.type(within(dialog()).getByRole("textbox", { name: /Reason/ }), "Test email arrived");
    await user.click(within(dialog()).getByRole("button", { name: "Put live" }));
    expect(await within(dialog()).findByText("This needs a verified domain of the store's or the group's own, and there is none yet.")).toBeInTheDocument();
    expect(within(dialog()).getByText("Verify the dealer's domain first.")).toBeInTheDocument();
    expect(within(dialog()).getByText(/Code for support: own-domain-required/)).toBeInTheDocument();
    expect(screen.getAllByRole("heading", { level: 1, name: "Cedar Fictional Motors", hidden: true })).toHaveLength(1);
  });

  it("Eu_region_must_be_confirmed_before_keys", async () => {
    const { fake, user } = await open();
    const region = within(panel()).getByRole("combobox", { name: /in the EU region/ });
    await user.click(within(panel()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(await within(panel()).findByText("Choose an answer.")).toBeInTheDocument();
    await user.selectOptions(region, "Yes, it is in the EU region");
    await user.click(within(panel()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(await within(panel()).findByText("EU-region SendGrid accounts are not supported yet. Tell the dealer, and stop here.")).toBeInTheDocument();
    await user.selectOptions(region, "We do not know yet");
    await user.click(within(panel()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(await within(panel()).findByText("Ask the dealer first: EU-region SendGrid accounts are not supported yet.")).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(fake, "connections")).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();

    await user.selectOptions(region, "No, it is not in the EU region");
    await user.click(within(panel()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(within(dialog()).getByText("Region: global (not the EU region), as you confirmed.")).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(await within(panel()).findByText("The dealer's SendGrid account was saved. Enter its API key next.")).toBeInTheDocument();
    expect(writes(fake, "connections").map((r) => r.body)).toEqual([
      { rooftopId: null, provider: "SendGrid", channel: "Email", ownership: "Dealer", config: { region: "Global" } },
    ]);
    // The one-time webhook key of the answer is kept nowhere.
    expect(document.body).not.toHaveTextContent("fake-route-key-shown-once-0001");
  });

  it("Someone_else_saving_the_account_meanwhile_means_nothing_is_sent", async () => {
    const { fake, user } = await open();
    await user.selectOptions(within(panel()).getByRole("combobox", { name: /in the EU region/ }), "No, it is not in the EU region");
    await user.click(within(panel()).getByRole("button", { name: "Save the SendGrid account" }));
    fake.answerWith("connections-list", () => HttpResponse.json([draft()]));
    await user.click(within(dialog()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(await within(panel()).findByText(/already under way, so nothing new was started/)).toBeInTheDocument();
    expect(writes(fake, "connections")).toHaveLength(0);
  });

  it("A_different_account_is_offered_only_while_no_key_is_stored", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-email-account" });
    await user.click(within(panel()).getByRole("button", { name: "Use a different SendGrid account" }));
    await user.type(within(dialog()).getByRole("textbox", { name: /Reason/ }), "Wrong account");
    await user.click(within(dialog()).getByRole("button", { name: "Switch this one off" }));
    expect(await toast("The connection was switched off. Save the dealer's SendGrid account again.")).toBeInTheDocument();
    expect(writes(fake, "connection-status")[0]?.body).toEqual({ status: "Disabled", reason: "Wrong account" });
    expect(await within(panel()).findByRole("combobox", { name: /in the EU region/ })).toBeInTheDocument();
  });

  it("No_different_account_once_a_key_is_stored", async () => {
    await open({ connections: [active()] }, { step: "own-email-account" });
    expect(within(panel()).getByText("SendGrid account id: 1000001")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Use a different SendGrid account" })).not.toBeInTheDocument();
  });

  it("Sendgrid_keys_list_the_eight_permissions", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-email-keys" });
    const table = within(panel()).getByRole("table", { name: "The permissions the dealer's SendGrid API key needs" });
    expect(within(table).getAllByRole("rowheader").map((c) => c.textContent)).toEqual([
      "mail.send",
      "user.username.read",
      "user.webhooks.event.settings.read",
      "user.webhooks.event.settings.update",
      "whitelabel.read",
      "whitelabel.create",
      "whitelabel.update",
      "suppression.bounces.delete",
    ]);
    expect(within(table).getByText("to lift a bounce when staff clear an address")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    await typeKey(user, badKey);
    expect(await within(panel()).findByText("Nothing was stored. Keys stored before stay in use.")).toBeInTheDocument();
    await typeKey(user, goodKey);
    expect(await toast("The keys were checked with SendGrid and saved.")).toBeInTheDocument();
    expect(await within(panel()).findByText("SendGrid accepted the key. Switch the connection on to use it for email.")).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Switch the connection on" }));
    await user.type(within(dialog()).getByRole("textbox", { name: /Reason/ }), "Key accepted");
    await user.click(within(dialog()).getByRole("button", { name: "Switch it on" }));
    expect(await within(panel()).findByText(/The connection is switched on: Cedar Fictional Motors's email goes through/)).toBeInTheDocument();
    expect(writes(fake, "secret")).toHaveLength(2);
  });

  it("Sendgrid_key_is_cleared_and_never_persisted", async () => {
    const logs = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const { app, user } = await open({ connections: [draft()] }, { step: "own-email-keys" });
    const field = within(panel()).getByLabelText(/^API key/);
    expect(field).toHaveAttribute("type", "password");
    expect(field).toHaveAttribute("autocomplete", "new-password");
    await typeKey(user, badKey);
    await within(panel()).findByText("Nothing was stored. Keys stored before stay in use.");
    expect(within(panel()).getByLabelText(/^API key/)).toHaveValue("");
    await typeKey(user, goodKey);
    await toast("The keys were checked with SendGrid and saved.");
    for (const secret of [goodKey, badKey]) {
      expect(document.body).not.toHaveTextContent(secret);
      expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.state))).not.toContain(secret);
      expect(JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state))).not.toContain(secret);
      expect(app.locations.join(" ")).not.toContain(secret);
      expect(JSON.stringify(app.states)).not.toContain(secret);
      for (const storage of [localStorage, sessionStorage]) {
        const stored = Array.from({ length: storage.length }, (_, i) => `${storage.key(i) ?? ""}=${storage.getItem(storage.key(i) ?? "") ?? ""}`);
        expect(stored.join("\n")).not.toContain(secret);
      }
      for (const spy of logs) expect(JSON.stringify(spy.mock.calls)).not.toContain(secret);
    }
  });

  it.each([
    ["webhook-limit-reached", { [goodKey]: account({ maxWebhooks: 2, webhooks: [{ id: "a", host: "crm.example.com" }, { id: "b", host: "stats.example.org" }] }) }, {}, /dealer removes one of their webhooks/],
    ["sendgrid-webhook-create-forbidden", { [goodKey]: account({ refuseWebhookCreate: true }) }, {}, /check the key's permissions with SendGrid, then connect again/],
    ["sendgrid-region-not-supported", { [goodKey]: account() }, { config: { region: "Eu", verifiedAccountRef: "1000001" } }, /Ask about the region before starting/],
  ] as const)("Connect_refusals_show_their_remedies (%s)", async (code, accounts, overrides, remedy) => {
    const { fake, user } = await open({ connections: [active(overrides)], sendGridAccounts: { ...accounts } }, { step: "own-connect" });
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    expect(await within(panel()).findByText(remedy)).toBeInTheDocument();
    expect(within(panel()).getAllByText(new RegExp(`Code for support: ${code}`)).length).toBeGreaterThan(0);
    if (code === "webhook-limit-reached") expect(within(panel()).getByText("The account's event webhooks now send to: crm.example.com, stats.example.org.")).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(fake, "email/adopt").map((r) => r.body)).toEqual([{ replaceWebhook: false }]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Replacing_a_webhook_is_confirmed_from_the_refusals_hosts_only", async () => {
    const { fake, user } = await open(
      { connections: [active()], sendGridAccounts: { [goodKey]: account({ maxWebhooks: 1, webhooks: [{ id: "theirs", host: "crm.example.com" }] }) } },
      { step: "own-connect" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    const replace = await screen.findByRole("dialog", { name: "Replace the webhook in Cedar Fictional Motors's SendGrid account?" });
    expect(within(replace).getByText(/The account's only event webhook now sends to crm\.example\.com\. Connecting replaces it/)).toBeInTheDocument();
    expect(within(replace).getByText("If the dealer changes the webhook in the meantime, that one is replaced instead.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(replace).getByRole("button", { name: "Replace the webhook and connect" }));
    expect(await within(panel()).findByText("The dealer's SendGrid account is connected.")).toBeInTheDocument();
    expect(writes(fake, "email/adopt").map((r) => r.body)).toEqual([{ replaceWebhook: false }, { replaceWebhook: true }]);
  });

  it("Our_own_host_is_hedged_as_possibly_another_connection", async () => {
    const { user } = await open(
      { connections: [active()], sendGridAccounts: { [goodKey]: account({ maxWebhooks: 1, webhooks: [{ id: "x", host: fakeWebhookHost, of: "another" }] }) } },
      { step: "own-connect" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    const replace = await screen.findByRole("dialog", { name: /Replace the webhook/ });
    expect(within(replace).getByText(new RegExp(`sends to ${fakeWebhookHost.replace(/\./g, "\\.")}, DealerDynamo's own address, but it may belong to another DealerDynamo connection`))).toBeInTheDocument();
  });

  it("A_refusal_without_hosts_offers_no_replacement", async () => {
    const { fake, user } = await open({ connections: [active()] }, { step: "own-connect" });
    fake.answerWith("email/adopt", () =>
      problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "webhooks-would-be-replaced", detail: "The account's event webhook already sends to crm.example.com." }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    expect((await within(panel()).findAllByText(/Code for support: webhooks-would-be-replaced/)).length).toBeGreaterThan(0);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(fake, "email/adopt")).toHaveLength(1);
  });

  it("Managed_era_progress_shows_the_mode_switch_remedy_and_offers_no_connect", async () => {
    await open({ connections: [active()], rows: [{ track: "EmailGroup", step: "subuser", status: "Done" }] }, { step: "own-connect" });
    expect(within(panel()).getAllByText(/Code for support: mode-switch-not-supported/).length).toBeGreaterThan(0);
    expect(within(panel()).queryByRole("button", { name: /Connect/ })).not.toBeInTheDocument();
  });

  it("A_refusal_naming_the_sending_domain_step_names_connect_account_in_this_mode", async () => {
    const { fake, user } = await open({ connections: [active()], rows: connectedRows() }, { step: "group-domain-requested" });
    fake.answerWith("email/own-domain", () =>
      problemResponse(409, "onboarding-out-of-order", "An earlier onboarding step is not done.", { blockingStep: "subdomain", reasonCode: "subdomain-required" }),
    );
    await user.type(within(panel()).getByRole("textbox", { name: /^Domain/ }), "cedar.example.com");
    await user.click(within(panel()).getByRole("button", { name: "Request the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Set up the domain" }));
    await user.click(await within(panel()).findByRole("button", { name: "Go to Connect account" }));
    expect(await screen.findByRole("heading", { level: 3, name: /Connect account/ })).toHaveFocus();
  });

  it("Drift_banner_offers_the_repair", async () => {
    const { user } = await open({ connections: [active()], rows: connectedRows("webhooks-changed", "ActionRequired") }, { step: "test-send" });
    expect(screen.getByText(/^Connect account: /)).toBeInTheDocument();
    expect(screen.getByText("Connect the account again there.")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Go to Connect account" }));
    expect(await screen.findByRole("heading", { level: 3, name: /Connect account/ })).toHaveFocus();
    expect(within(panel()).getByRole("button", { name: "Connect again" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Drift_banner_for_a_refused_or_forbidden_key_points_to_keys", async () => {
    const { user } = await open({ connections: [active({ status: "AuthFailed", lastError: "sendgrid-auth-failed" })], rows: connectedRows() }, { step: "own-connect" });
    expect(screen.getByText(/^Keys: /)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Go to Keys" }));
    expect(await screen.findByRole("heading", { level: 3, name: /Keys/ })).toHaveFocus();
  });

  it("Drift_banner_for_a_forbidden_key_keeps_email_live_and_offers_keys", async () => {
    await open({ connections: [active()], rows: connectedRows("sendgrid-forbidden") }, { step: "test-send" });
    expect(screen.getByText(/^Connect account: /)).toBeInTheDocument();
    expect(screen.getByText("Or enter a working key there.")).toBeInTheDocument();
  });

  it("Test_email_offers_only_stores_with_a_domain_and_not_while_the_connection_cannot_send", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com")];
    await open({ connections: [active()], rows }, { step: "test-send" });
    const store = within(panel()).getByRole("combobox", { name: /^Send from/ });
    expect(within(store).getAllByRole("option").map((o) => o.textContent)).toEqual(["Example North Store"]);
    expect(within(panel()).getByText("Not offered, because they have no domain in use: Example South Store.")).toBeInTheDocument();
  });

  it("Test_email_is_not_offered_while_the_connection_is_not_switched_on", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com")];
    await open({ connections: [active({ status: "Draft" })], rows }, { step: "test-send" });
    expect(within(panel()).getByText(/not switched on yet, so a test email would not be sent/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /Send a test email/ })).not.toBeInTheDocument();
  });

  it("A_refused_dealer_key_while_reading_records_points_to_keys", async () => {
    const rows = [...connectedRows(), { track: "EmailGroupDomain", step: "domain-requested", status: "Done", providerRef: "cedar.example.com" }] as StepRowFixture[];
    const { fake, user } = await open({ connections: [active()], rows }, { step: "group-domain-requested" });
    await within(panel()).findByRole("table", { name: "DNS records for cedar.example.com" });
    fake.sendGridRejectsKey();
    await user.click(within(panel()).getByRole("button", { name: "Show the records again" }));
    expect(await within(panel()).findByText("SendGrid no longer accepts the dealer's key, so the records could not be read.")).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Go to Keys" }));
    expect(await screen.findByRole("heading", { level: 3, name: /Keys/ })).toHaveFocus();
  });

  it("A_refused_key_on_a_domain_step_is_worded_for_either_account", async () => {
    const { fake, user } = await open({ connections: [active()], rows: connectedRows() }, { step: "group-domain-requested" });
    fake.answerWith("email/own-domain", () => problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "sendgrid-parent-auth-failed" }));
    await user.type(within(panel()).getByRole("textbox", { name: /^Domain/ }), "cedar.example.com");
    await user.click(within(panel()).getByRole("button", { name: "Request the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Set up the domain" }));
    expect((await within(panel()).findAllByText("SendGrid did not accept the key it was called with.")).length).toBeGreaterThan(0);
    expect(within(panel()).getAllByText(/For a dealer's own account, enter a working key on the Keys step/).length).toBeGreaterThan(0);
  });

  it("Closed_dealer_is_read_only", async () => {
    const rows = [...connectedRows(), { track: "EmailGroupDomain", step: "domain-requested", status: "Done", providerRef: "cedar.example.com" }] as StepRowFixture[];
    const { fake, user } = await open({ connections: [draft()], rows }, { step: "own-email-keys", dealer: { status: "Closed" } });
    expect(within(panel()).queryByRole("button", { name: /Enter the key|Switch/ })).not.toBeInTheDocument();
    for (const step of [/SendGrid account/, /Connect account/, /Request the dealer's domain/, /Test email/]) {
      await user.click(within(rail()).getByRole("button", { name: step }));
      await waitFor(() => {
        expect(within(panel()).queryByRole("button", { name: /Save|Connect|Show the records|Use a different|Send a test/ })).not.toBeInTheDocument();
      });
    }
    expect(fake.requests.filter((r) => r.path === "email/own-domain")).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_store_whose_conditions_hold_is_not_live_while_the_connection_is_not_switched_on", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com"), { track: "EmailGroup", step: "test-send", status: "Done" }, { track: "EmailGroup", step: "live", status: "Done" }] as StepRowFixture[];
    await open({ connections: [active({ status: "AuthFailed", lastError: "sendgrid-auth-failed" })], rows }, { step: "live" });
    expect(within(panel()).getByText(/Example North Store: Not sending: the dealer's SendGrid connection is not switched on, or SendGrid refuses its key/)).toBeInTheDocument();
    expect(within(panel()).queryByText("Example North Store: Live")).not.toBeInTheDocument();
  });

  it("The_account_step_shows_the_stored_region_and_an_unsupported_one_with_its_remedy", async () => {
    await open({ connections: [draft({ config: { region: "Eu" } })] }, { step: "own-email-account" });
    expect(within(panel()).getByText("This connection is set to the Eu region, which is not supported yet.")).toBeInTheDocument();
    expect(within(panel()).getByText(/Switch it off with "Use a different SendGrid account"/)).toBeInTheDocument();
    expect(within(panel()).getByText("Region: Eu")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_connections_read_before_saving_the_account_creates_nothing", async () => {
    const { fake, user } = await open();
    await user.selectOptions(within(panel()).getByRole("combobox", { name: /in the EU region/ }), "No, it is not in the EU region");
    await user.click(within(panel()).getByRole("button", { name: "Save the SendGrid account" }));
    fake.answerWith("connections-list", () => problemResponse(403, "forbidden", "Not allowed."));
    await user.click(within(dialog()).getByRole("button", { name: "Save the SendGrid account" }));
    expect(await within(panel()).findByText("The dealer's connections could not be read, so nothing was created.")).toBeInTheDocument();
    expect(writes(fake, "connections")).toHaveLength(0);
  });

  it("Closing_the_replacement_sends_nothing_and_connect_then_asks_again_without_consent", async () => {
    const { fake, user } = await open(
      { connections: [active()], sendGridAccounts: { [goodKey]: account({ maxWebhooks: 1, webhooks: [{ id: "theirs", host: "crm.example.com" }] }) } },
      { step: "own-connect" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    const replace = await screen.findByRole("dialog", { name: /Replace the webhook/ });
    await user.click(within(replace).getByRole("button", { name: "Cancel" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(fake, "email/adopt").map((r) => r.body)).toEqual([{ replaceWebhook: false }]);
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    await screen.findByRole("dialog", { name: /Replace the webhook/ });
    expect(writes(fake, "email/adopt").map((r) => r.body)).toEqual([{ replaceWebhook: false }, { replaceWebhook: false }]);
  });

  it("Pressing_replace_twice_sends_one_replacement", async () => {
    const { fake, user } = await open(
      { connections: [active()], sendGridAccounts: { [goodKey]: account({ maxWebhooks: 1, webhooks: [{ id: "theirs", host: "crm.example.com" }] }) } },
      { step: "own-connect" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    const replace = await screen.findByRole("dialog", { name: /Replace the webhook/ });
    const release = fake.holdActions();
    await user.click(within(replace).getByRole("button", { name: "Replace the webhook and connect" }));
    await vi.waitFor(() => {
      expect(writes(fake, "email/adopt")).toHaveLength(2);
    });
    await user.click(within(replace).getByRole("button", { name: "Replace the webhook and connect" }));
    release();
    expect(await within(panel()).findByText("The dealer's SendGrid account is connected.")).toBeInTheDocument();
    expect(writes(fake, "email/adopt").map((r) => r.body)).toEqual([{ replaceWebhook: false }, { replaceWebhook: true }]);
  });

  it("A_webhook_address_that_is_not_a_url_is_worded_as_such", async () => {
    const { user } = await open(
      { connections: [active()], sendGridAccounts: { [goodKey]: account({ maxWebhooks: 1, webhooks: [{ id: "odd", host: "(not a URL)" }] }) } },
      { step: "own-connect" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    const replace = await screen.findByRole("dialog", { name: /Replace the webhook/ });
    expect(within(replace).getByText(/now sends to an address that is not a valid web address/)).toBeInTheDocument();
    expect(within(replace).queryByText(/\(not a URL\)/)).not.toBeInTheDocument();
  });

  it("The_replacement_closes_with_a_line_when_a_re_read_shows_the_account_connected_meanwhile", async () => {
    const { app, fake, user } = await open(
      { connections: [active()], sendGridAccounts: { [goodKey]: account({ maxWebhooks: 1, webhooks: [{ id: "theirs", host: "crm.example.com" }] }) } },
      { step: "own-connect" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Connect the account" }));
    await user.click(within(dialog()).getByRole("button", { name: "Connect the account" }));
    await screen.findByRole("dialog", { name: /Replace the webhook/ });
    for (const row of connectedRows()) fake.setStep(row);
    await app.queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
    expect(await screen.findByText("The account was connected meanwhile, so nothing needs to be replaced and nothing was sent.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(writes(fake, "email/adopt")).toHaveLength(1);
  });

  it("Test_email_store_choice_follows_the_stores_with_a_domain_and_is_never_silent", async () => {
    const { app, fake, user } = await open({ connections: [active()], rows: connectedRows() }, { step: "test-send" });
    const store = () => within(panel()).getByRole("combobox", { name: /^Send from/ });
    expect(within(panel()).getByText(/Verify the dealer's domain or a store's own domain first/)).toBeInTheDocument();
    expect(store()).toHaveValue("");
    // One store gets a domain: it is chosen, visibly (the only option).
    for (const row of storeDomain(north, "cedar-north.example.com")) fake.setStep(row);
    await app.queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
    await waitFor(() => {
      expect(store()).toHaveValue(north);
    });
    expect(within(store()).getAllByRole("option").map((o) => o.textContent)).toEqual(["Example North Store"]);
    // A second one: the choice made for the person is undone.
    for (const row of storeDomain(south, "cedar-south.example.com")) fake.setStep(row);
    await app.queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
    await waitFor(() => {
      expect(store()).toHaveValue("");
    });
    await user.type(within(panel()).getByRole("textbox", { name: /Email address to send to/ }), customer);
    await user.click(within(panel()).getByRole("button", { name: "Send a test email" }));
    expect(await within(panel()).findByText("Choose the store the test email is sent from.")).toBeInTheDocument();
    expect(store()).toHaveFocus();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("Another_test_email_says_what_happens_to_the_done_step", async () => {
    const rows = [...connectedRows(), ...storeDomain(north, "cedar-north.example.com"), { track: "EmailGroup", step: "test-send", status: "Done" }, { track: "EmailGroup", step: "live", status: "Done" }] as StepRowFixture[];
    const { fake, user } = await open({ connections: [active()], rows }, { step: "test-send" });
    await user.type(within(panel()).getByRole("textbox", { name: /Email address to send to/ }), customer);
    await user.click(within(panel()).getByRole("button", { name: "Send another test email" }));
    expect(within(dialog()).getByText("Example North Store already sends email and stays that way; the result shows on this step.")).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Send the test email" }));
    await within(panel()).findByText(/The test email was queued to be sent/);
    expect(fake.overview().tracks.find((t) => t.track === "EmailGroup")?.units[0]?.steps.find((x) => x.step === "test-send")).toMatchObject({ status: "Done", lastError: "test-send-pending" });
  });
});
