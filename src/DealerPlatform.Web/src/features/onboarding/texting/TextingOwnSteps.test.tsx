import { screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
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
  type StepRowFixture,
  type TwilioServiceFixture,
} from "../../../test/fixtures/onboarding";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { DealerLayout } from "../../dealers/DealerLayout";
import { TextingWizardPage } from "./TextingWizardPage";

// Bring-your-own Twilio (Task 14). Every SID, token and number here is made up and does not look like a real credential.
const tenantId = fakeTenantId(62);
const north = fakeRooftopId(1);
const south = fakeRooftopId(2);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: south, name: "Example South Store" },
];
const sid = "TestAccount0001";
const goodToken = "not-a-real-token-one";
const badToken = "not-a-real-token-two";
const keySecret = "not-a-real-key-secret";
const contract = [
  entitlement({ id: fakeEntitlementId(70), key: "sms.included", value: "true" }),
  entitlement({ id: fakeEntitlementId(71), key: "sms.dealerOwnedAccount", value: "true" }),
];
const draft = (overrides: Parameters<typeof connection>[1] = {}) =>
  connection("Sms", { ownership: "Dealer", status: "Draft", secretVersion: 0, config: { accountSid: sid }, ...overrides });
const active = (overrides: Parameters<typeof connection>[1] = {}) =>
  connection("Sms", {
    ownership: "Dealer",
    status: "Active",
    secretVersion: 1,
    secretHint: "-one",
    secretSetAt: "2026-12-09T12:00:00Z",
    secretSetBy: fakeOperatorId,
    lastVerifiedAt: "2026-12-09T12:00:00Z",
    config: { accountSid: sid, verifiedAccountRef: sid },
    ...overrides,
  });
const service = (overrides: Partial<TwilioServiceFixture> = {}): TwilioServiceFixture => ({
  sid: "TestService0001",
  friendlyName: "Cedar texting",
  campaignStatus: "VERIFIED",
  numbers: [
    { sid: "TestNumber0001", e164: "+15550100001" },
    { sid: "TestNumber0002", e164: "+15550100002" },
  ],
  inboundHost: null,
  statusHost: null,
  ...overrides,
});
/** The group's registration steps as the adoption leaves them. */
const adopted = (lastError: string | null = null, status: StepRowFixture["status"] = "Done"): StepRowFixture[] => [
  { track: "SmsBrand", step: "business-profile", status: "Done", adopted: true },
  { track: "SmsBrand", step: "brand", status: "Done", adopted: true },
  { track: "SmsBrand", step: "campaign", status: "Done", adopted: true, providerRef: "TestCampaign0001" },
  { track: "SmsBrand", step: "messaging-service", status, adopted: true, providerRef: "TestService0001", lastError },
];
const connected = (overrides: Parameters<typeof connection>[1] = {}) =>
  active({ config: { accountSid: sid, verifiedAccountRef: sid, messagingServiceSid: "TestService0001" }, ...overrides });

async function open(options: Partial<FakeOnboardingOptions> = {}, { step, store, dealer = {} }: { step?: string; store?: string; dealer?: Partial<TenantDetail> } = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeLimits(tenantId).handlers);
  server.use(
    ...fakeDealer(
      tenantDetail({ id: tenantId, name: "Cedar Fictional Motors", rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })), ...dealer }),
    ).handlers,
  );
  const fake = fakeOnboarding(tenantId, {
    rooftops,
    entitlements: contract,
    twilioAccounts: { [sid]: { authToken: goodToken, apiKey: { sid: "test-key-1", secret: keySecret }, services: [service()] } },
    ...options,
  });
  server.use(...fake.handlers);
  const view = step === undefined && store === undefined ? undefined : { ...(step === undefined ? {} : { step }), ...(store === undefined ? {} : { store }) };
  const app = renderApp(paths.dealerTexting(tenantId, view), undefined, {
    routes: withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
      `${routePatterns.dealer}/texting`,
      <TextingWizardPage now={() => fakeServerNow} />,
    ),
  });
  await screen.findByRole("heading", { level: 1, name: "Cedar Fictional Motors" });
  await screen.findByRole("navigation", { name: "Texting setup steps" });
  return { app, fake, user: userEvent.setup() };
}

const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const railButton = (name: RegExp) => within(screen.getByRole("navigation", { name: "Texting setup steps" })).getByRole("button", { name });
const writes = (fake: { requests: OnboardingRequest[] }, path: string) => fake.requests.filter((r) => r.method !== "GET" && r.path === path);
const toast = async (text: string) => within(await screen.findByRole("region", { name: "Notifications" })).findByText(text);

async function typeKeys(user: UserEvent, token: string, key?: { sid: string; secret: string }) {
  await user.type(within(panel()).getByLabelText(/^Auth Token/), token);
  if (key !== undefined) {
    await user.clear(within(panel()).getByRole("textbox", { name: /API key SID/ }));
    await user.type(within(panel()).getByRole("textbox", { name: /API key SID/ }), key.sid);
    await user.type(within(panel()).getByLabelText(/^API key secret/), key.secret);
  }
  await user.click(within(panel()).getByRole("button", { name: "Check and save the keys" }));
}

afterEach(() => {
  vi.restoreAllMocks();
  localStorage.clear();
  sessionStorage.clear();
});

describe("Bring-your-own texting", () => {
  it("Dealer_with_the_limit_and_no_connection_starts_at_the_twilio_account_step", async () => {
    await open();
    expect(await screen.findByRole("heading", { level: 3, name: "Step 1: Twilio account" })).toBeInTheDocument();
    const rail = screen.getByRole("navigation", { name: "Texting setup steps" });
    expect(within(rail).getAllByRole("button").map((b) => b.textContent)).toEqual([
      expect.stringContaining("Twilio account"),
      expect.stringContaining("Keys"),
      expect.stringContaining("Choose messaging service"),
      expect.stringContaining("Carrier opt-out"),
      expect.stringContaining("Choose number"),
      expect.stringContaining("Test text"),
      expect.stringContaining("Go live"),
    ]);
    // None of the managed steps or controls.
    expect(screen.queryByText(/Register business|Business details|Phone number/)).not.toBeInTheDocument();
    expect(screen.queryByRole("combobox", { name: /Brand registration/ })).not.toBeInTheDocument();
    expect(screen.getByText(/in the dealer's own Twilio account \(bring-your-own\)/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Twilio_account_is_saved_once_with_the_stop_choice_and_its_one_time_key_is_kept_nowhere", async () => {
    const { app, fake, user } = await open();
    const box = panel();
    await user.type(within(box).getByRole("textbox", { name: /Account SID/ }), "Test-1");
    await user.click(within(box).getByRole("button", { name: "Save the Twilio account" }));
    expect(await within(box).findByText(/letters and digits only/)).toBeInTheDocument();
    await user.clear(within(box).getByRole("textbox", { name: /Account SID/ }));
    await user.type(within(box).getByRole("textbox", { name: /Account SID/ }), sid);
    await user.click(within(box).getByRole("checkbox", { name: "Twilio already sends STOP replies for this account" }));
    await user.click(within(box).getByRole("button", { name: "Save the Twilio account" }));
    const dialog = await screen.findByRole("dialog", { name: `Save ${sid} as Cedar Fictional Motors's own Twilio account?` });
    expect(within(dialog).getByText(/Nothing is created or changed in that account/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog).getByRole("button", { name: "Save the Twilio account" }));
    expect(await within(panel()).findByText("The dealer's Twilio account was saved. Enter its keys next.")).toBeInTheDocument();
    expect(writes(fake, "connections")).toHaveLength(1);
    expect(writes(fake, "connections")[0]?.body).toEqual({
      rooftopId: null,
      provider: "Twilio",
      channel: "Sms",
      ownership: "Dealer",
      config: { accountSid: sid, providerHandlesStopReply: true },
    });
    await waitFor(() => {
      expect(railButton(/^1\. Twilio account, Done$/)).toBeInTheDocument();
    });
    expect(screen.getByTestId("wizard-announcer")).not.toHaveTextContent("Twilio account");
    expect(within(panel()).getByText(`Account SID: ${sid}`)).toBeInTheDocument();
    // The answer's webhook key is nowhere: not shown, not in the query or mutation caches.
    const routeKey = "fake-route-key-shown-once-0001";
    expect(document.body).not.toHaveTextContent(routeKey);
    expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.state.data ?? null))).not.toContain(routeKey);
    expect(JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state))).not.toContain(routeKey);
  });

  it("Someone_else_saving_the_account_meanwhile_means_nothing_is_sent", async () => {
    const { fake, user } = await open();
    await user.type(within(panel()).getByRole("textbox", { name: /Account SID/ }), sid);
    await user.click(within(panel()).getByRole("button", { name: "Save the Twilio account" }));
    const dialog = await screen.findByRole("dialog");
    // Another operator creates the connection while the dialog is open (as the server would: a Draft dealer connection).
    await fetch(new URL(`/ops/tenants/${tenantId}/connections`, window.location.origin), {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ provider: "Twilio", channel: "Sms", ownership: "Dealer", config: { accountSid: sid } }),
    });
    const before = writes(fake, "connections").length;
    await user.click(within(dialog).getByRole("button", { name: "Save the Twilio account" }));
    expect(await within(panel()).findByText("This was already under way, so nothing new was started.")).toBeInTheDocument();
    expect(writes(fake, "connections")).toHaveLength(before);
  });

  it("Stop_reply_choice_explains_both_directions_and_can_be_changed_with_a_reason", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-account" });
    // Both consequences are on the step before it is saved (here: in the facts of the current setting and the change dialog).
    expect(within(panel()).getByText(/STOP replies: DealerDynamo sends its own STOP confirmation/)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Change the STOP setting" }));
    const dialog = await screen.findByRole("dialog", { name: "Change the STOP setting?" });
    expect(within(dialog).getByText(/After the change: Twilio answers STOP itself/)).toBeInTheDocument();
    expect(within(dialog).getByText(/while Twilio's own STOP replies are switched off, the customer gets no confirmation at all/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog).getByRole("button", { name: "Change the setting" }));
    expect(await within(dialog).findByText("Enter a reason.")).toBeInTheDocument();
    expect(writes(fake, "stop-reply")).toHaveLength(0);
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "The dealer's account has Twilio's STOP replies on");
    await user.click(within(dialog).getByRole("button", { name: "Change the setting" }));
    expect(await toast("The STOP setting was changed.")).toBeInTheDocument();
    expect(writes(fake, "stop-reply")[0]).toMatchObject({
      ifMatch: `"${draft().rowVersion}"`,
      body: { providerHandlesStopReply: true, reason: "The dealer's account has Twilio's STOP replies on" },
    });
    await waitFor(() => {
      expect(within(panel()).getByText(/STOP replies: Twilio answers STOP itself/)).toBeInTheDocument();
    });
    // And back, with the other direction's consequence.
    await user.click(within(panel()).getByRole("button", { name: "Change the STOP setting" }));
    const back = await screen.findByRole("dialog", { name: "Change the STOP setting?" });
    expect(within(back).getByText(/while Twilio's own STOP replies are switched on, the customer may get two confirmations, or Twilio may block ours/)).toBeInTheDocument();
  });

  it("Stop_choice_on_a_new_account_states_both_consequences", async () => {
    await open();
    expect(within(panel()).getByText(/If you tick it while Twilio's own STOP replies are switched off, the customer gets no confirmation at all/)).toBeInTheDocument();
    expect(within(panel()).getByText(/If you leave it unticked while Twilio's own STOP replies are switched on, the customer may get two confirmations, or Twilio may block ours/)).toBeInTheDocument();
  });

  it("A_different_account_sid_is_offered_only_while_no_keys_are_stored", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-account" });
    await user.click(within(panel()).getByRole("button", { name: "Use a different Account SID" }));
    const dialog = await screen.findByRole("dialog", { name: "Use a different Account SID?" });
    expect(within(dialog).getByText(/Nothing is changed in the dealer's Twilio account/)).toBeInTheDocument();
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Mistyped Account SID");
    await user.click(within(dialog).getByRole("button", { name: "Switch this one off" }));
    await waitFor(() => {
      expect(within(panel()).getByRole("textbox", { name: /Account SID/ })).toHaveFocus();
    });
    expect(writes(fake, "connection-status")[0]?.body).toEqual({ status: "Disabled", reason: "Mistyped Account SID" });
  });

  it("No_different_account_sid_once_keys_are_stored", async () => {
    await open({ connections: [active()] }, { step: "own-account" });
    expect(within(panel()).queryByRole("button", { name: "Use a different Account SID" })).not.toBeInTheDocument();
    expect(within(panel()).getByRole("button", { name: "Change the STOP setting" })).toBeInTheDocument();
  });

  it("Key_fields_are_cleared_and_never_persisted", async () => {
    const logs = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const { app, fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    const token = within(panel()).getByLabelText(/^Auth Token/);
    expect(token).toHaveAttribute("type", "password");
    expect(token).toHaveAttribute("autocomplete", "off");
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveAttribute("type", "password");
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveAttribute("autocomplete", "off");
    expect(await axe(document.body)).toHaveNoViolations();

    // A refused save: the secret fields are empty afterwards (the API key SID, not a secret, stays for the retry).
    await typeKeys(user, badToken, { sid: "test-key-1", secret: keySecret });
    expect(await within(panel()).findByText(/Twilio did not accept the keys/)).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/^Auth Token/)).toHaveValue("");
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveValue("");
    expect(within(panel()).getByRole("textbox", { name: /API key SID/ })).toHaveValue("test-key-1");

    // A refused submit in the form itself empties them too.
    await user.type(within(panel()).getByLabelText(/^API key secret/), keySecret);
    await user.click(within(panel()).getByRole("button", { name: "Check and save the keys" }));
    expect(await within(panel()).findByText("Enter the Auth Token.")).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveValue("");

    // An accepted save: the form closes, and opening it again shows empty fields.
    await typeKeys(user, goodToken, { sid: "test-key-1", secret: keySecret });
    expect(await toast("The keys were checked with Twilio and saved.")).toBeInTheDocument();
    await waitFor(() => {
      expect(within(panel()).queryByLabelText(/^Auth Token/)).not.toBeInTheDocument();
    });
    expect(writes(fake, "secret")).toHaveLength(2);
    await user.click(within(panel()).getByRole("button", { name: "Enter new keys" }));
    expect(within(panel()).getByLabelText(/^Auth Token/)).toHaveValue("");
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveValue("");

    // Nowhere kept: not shown, not in the query or mutation caches, the address, storage or a log line.
    for (const secret of [goodToken, badToken, keySecret]) {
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

  it("Rejected_key_shows_reason_and_retry_uses_the_new_etag", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    await typeKeys(user, badToken);
    const banner = await within(panel()).findByText(/Twilio did not accept the keys/);
    expect(banner).toBeInTheDocument();
    expect(within(panel()).getByText("Nothing was stored. Keys stored before stay in use.")).toBeInTheDocument();
    expect(within(panel()).getAllByText(/Code for support: twilio-auth-failed/).length).toBeGreaterThan(0);
    expect(await axe(document.body)).toHaveNoViolations();
    const first = writes(fake, "secret")[0];
    expect(first?.ifMatch).toBe(`"${draft().rowVersion}"`);
    // The retry carries the version the refusal answered with (it recorded the refusal), so it is not refused as stale.
    const recorded = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    expect(recorded).not.toBe(first?.ifMatch);
    await typeKeys(user, goodToken);
    expect(await toast("The keys were checked with Twilio and saved.")).toBeInTheDocument();
    expect(writes(fake, "secret")[1]?.ifMatch).toBe(recorded);
  });

  it("Account_changed_is_said_and_the_retry_uses_its_etag", async () => {
    const { fake, user } = await open({ connections: [active()] }, { step: "own-keys" });
    await user.click(within(panel()).getByRole("button", { name: "Enter new keys" }));
    fake.refuseNextKeys("account-changed");
    await typeKeys(user, goodToken);
    expect(await within(panel()).findByText(/different provider account than the one already connected/)).toBeInTheDocument();
    const recorded = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    await typeKeys(user, goodToken);
    expect(await toast("The keys were checked with Twilio and saved.")).toBeInTheDocument();
    expect(writes(fake, "secret")[1]?.ifMatch).toBe(recorded);
  });

  it("Keys_changed_by_someone_else_say_so_and_reload_pins_the_new_version", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    // The dealer enters keys in their administration area meanwhile: a new version.
    const current = fake.connections()[0];
    await fetch(new URL(`/ops/tenants/${tenantId}/connections/${current?.id ?? ""}/stop-reply`, window.location.origin), {
      method: "POST",
      headers: { "Content-Type": "application/json", "If-Match": `"${current?.rowVersion ?? ""}"` },
      body: JSON.stringify({ providerHandlesStopReply: true, reason: "Changed meanwhile" }),
    });
    await typeKeys(user, goodToken);
    expect(await within(panel()).findByText("Someone changed this connection after you opened the form, so nothing was stored.")).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/^Auth Token/)).toHaveValue("");
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(await toast("Reloaded. Enter the keys again.")).toBeInTheDocument();
    const pinned = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    await typeKeys(user, goodToken);
    expect(await toast("The keys were checked with Twilio and saved.")).toBeInTheDocument();
    expect(writes(fake, "secret")[1]?.ifMatch).toBe(pinned);
  });

  it("Stored_key_shows_hint_only", async () => {
    await open({ connections: [active()] }, { step: "own-keys" });
    expect(within(panel()).getByText("Key ending -one, set 9 Dec 2026 by you, verified")).toBeInTheDocument();
    expect(panel()).not.toHaveTextContent(goodToken);
    expect(within(panel()).queryByLabelText(/^Auth Token/)).not.toBeInTheDocument();
  });

  it("A_key_set_by_someone_else_says_so_without_naming_them", async () => {
    await open({ connections: [active({ secretSetBy: "00000000-0000-4000-8000-000000000099", secretHint: "****" })] }, { step: "own-keys" });
    expect(within(panel()).getByText("Key stored (too short to show its ending), set 9 Dec 2026 by someone else (staff or the dealer), verified")).toBeInTheDocument();
  });

  it("Keys_are_done_only_once_switched_on_with_a_reason", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    await typeKeys(user, goodToken);
    expect(await within(panel()).findByText("Twilio accepted the keys. Switch the connection on to use it for texts.")).toBeInTheDocument();
    await waitFor(() => {
      expect(railButton(/^2\. Keys, In progress$/)).toBeInTheDocument();
    });
    await user.click(within(panel()).getByRole("button", { name: "Switch the connection on" }));
    const dialog = await screen.findByRole("dialog", { name: "Switch on Cedar Fictional Motors's own Twilio connection?" });
    expect(within(dialog).getByText(/From then on this dealer's texts go through their own Twilio account/)).toBeInTheDocument();
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Dealer keys accepted");
    await user.click(within(dialog).getByRole("button", { name: "Switch it on" }));
    expect(await toast("The connection is switched on.")).toBeInTheDocument();
    await waitFor(() => {
      expect(railButton(/^2\. Keys, Done$/)).toBeInTheDocument();
    });
    // The person's own changes are said by their toasts, not by the rail as well.
    expect(screen.getByTestId("wizard-announcer")).not.toHaveTextContent("Keys");
    expect(writes(fake, "connection-status")[0]?.body).toEqual({ status: "Active", reason: "Dealer keys accepted" });
    await waitFor(() => {
      expect(within(panel()).getByText(/The connection is switched on/)).toHaveFocus();
    });
    expect(within(panel()).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
  });

  it("Candidates_show_campaign_status_and_webhook_hosts", async () => {
    const services = [
      service({ inboundHost: "crm.example.com", statusHost: fakeWebhookHost }),
      service({ sid: "TestService0002", friendlyName: "Old texting", campaignStatus: "FAILED", numbers: [], useInboundWebhookOnNumber: true }),
      service({ sid: "TestService0003", friendlyName: null, campaignStatus: null, numbers: [{ sid: "TestNumber0003", e164: "+15550100003" }], numbersTruncated: true }),
      service({ sid: "TestService0004", friendlyName: "In review", campaignStatus: "IN_PROGRESS" }),
    ];
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services } } }, { step: "own-service" });
    // Not read until asked.
    expect(fake.requests.some((r) => r.path === "sms/adoption")).toBe(false);
    expect(within(panel()).getByText(/it can take a while/)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    const table = await within(panel()).findByRole("table", { name: "The dealer's messaging services" });
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows[0]).toHaveTextContent("Cedar texting");
    expect(rows[0]).toHaveTextContent("Approved");
    expect(rows[0]).toHaveTextContent("Incoming texts: crm.example.com.");
    expect(rows[0]).toHaveTextContent(`Delivery results: ${fakeWebhookHost} (DealerDynamo).`);
    expect(within(rows[0] as HTMLElement).getByRole("cell", { name: "2" })).toBeInTheDocument();
    expect(rows[1]).toHaveTextContent("Rejected");
    expect(rows[1]).toHaveTextContent("It has no phone numbers");
    expect(rows[1]).toHaveTextContent("each number's own webhook");
    expect(rows[2]).toHaveTextContent("Unnamed service");
    expect(rows[2]).toHaveTextContent("No campaign");
    expect(rows[2]).toHaveTextContent("1 or more");
    expect(rows[2]).toHaveTextContent("Incoming texts: not set.");
    expect(rows[3]).toHaveTextContent("Not approved yet (Twilio says IN_PROGRESS)");
    expect(await axe(document.body)).toHaveNoViolations();
    // Read once; a re-render, a focus change or a poll does not read it again.
    expect(fake.requests.filter((r) => r.path === "sms/adoption")).toHaveLength(1);
  });

  it("Truncated_list_says_so", async () => {
    const { user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services: [service()], truncated: true } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    expect(await within(panel()).findByText(/The list was cut short/)).toBeInTheDocument();
  });

  it("A_refused_key_while_listing_points_to_keys", async () => {
    const { fake, user } = await open({ connections: [active()] }, { step: "own-service" });
    fake.twilioRejectsKeys();
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    expect(await within(panel()).findByText("Twilio no longer accepts the dealer's keys, so the list could not be read.")).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Go to Keys" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Step 2: Keys" })).toHaveFocus();
    });
    // The server marked the connection: the Keys step needs attention now.
    await waitFor(() => {
      expect(railButton(/^2\. Keys, Needs attention$/)).toBeInTheDocument();
    });
  });

  it("Replacing_foreign_webhooks_needs_confirmation", async () => {
    const services = [service({ inboundHost: "crm.example.com", statusHost: "status.example.com" })];
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const dialog = await screen.findByRole("dialog", { name: 'Connect "Cedar texting" for Cedar Fictional Motors?' });
    expect(within(dialog).getByText(/Its webhooks now go to crm.example.com and status.example.com. Connecting replaces them/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // Cancel sends nothing.
    await user.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(writes(fake, "sms/adopt-service")).toHaveLength(0);
    await user.click(within(panel()).getByRole("button", { name: "Connect Cedar texting" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service")).toHaveLength(1);
    expect(writes(fake, "sms/adopt-service")[0]?.body).toEqual({ rooftopId: null, messagingServiceSid: "TestService0001", replaceWebhooks: true });
    await waitFor(() => {
      expect(railButton(/^3\. Choose messaging service, Done$/)).toBeInTheDocument();
    });
  });

  it("Our_own_host_of_another_connection_asks_again_before_replacing", async () => {
    const services = [service({ inboundHost: fakeWebhookHost, statusHost: fakeWebhookHost, ourAddressesOf: "another" })];
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const first = await screen.findByRole("dialog");
    expect(within(first).queryByText(/Connecting replaces them/)).not.toBeInTheDocument();
    await user.click(within(first).getByRole("button", { name: "Connect the service" }));
    const second = await screen.findByText(/they may belong to another DealerDynamo connection/);
    expect(second).toHaveTextContent(fakeWebhookHost);
    expect(second).toHaveTextContent("that connection stops receiving this service's replies and STOP messages");
    expect(writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks)).toEqual([false]);
    await user.click(screen.getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks)).toEqual([false, true]);
  });

  it.each<[string, Partial<TwilioServiceFixture>, Partial<FakeOnboardingOptions>, RegExp]>([
    ["campaign-not-approved", { campaignStatus: "FAILED" }, {}, /The dealer must get the campaign approved in Twilio/],
    ["no-numbers", { numbers: [] }, {}, /The dealer must add their numbers to the service in Twilio/],
    ["inbound-webhook-on-number", { useInboundWebhookOnNumber: true }, {}, /The dealer switches that setting off in Twilio, then you connect again/],
    ["inbound-method-not-post", { inboundMethod: "GET" }, {}, /The dealer changes it to POST in Twilio, then you connect again/],
    [
      "service-already-adopted",
      {},
      { connections: [active({ config: { accountSid: sid, verifiedAccountRef: sid, messagingServiceSid: "TestService0009" } })] },
      /Ask engineering, because this needs engineering in this release/,
    ],
    // Managed-era progress recorded between the page's fresh read and the send (a race): the server refuses before calling Twilio.
    ["mode-switch-not-supported", {}, {}, /Report it to engineering, because switching a live channel between modes/],
  ])("Adopt_refusals_show_their_remedies: %s", async (code, overrides, options, remedy) => {
    const { fake, user } = await open(
      { connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services: [service(overrides)] } }, ...options },
      { step: "own-service" },
    );
    if (code === "mode-switch-not-supported") {
      fake.answerWith("sms/adopt-service", () =>
        problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "mode-switch-not-supported" }),
      );
    }
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: /^Connect/ }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: /Connect the service|Replace the webhooks and connect/ }));
    expect(await within(panel()).findByText(remedy)).toBeInTheDocument();
    expect(within(panel()).getAllByText(new RegExp(`Code for support: ${code}`)).length).toBeGreaterThan(0);
    // Nothing else changed: the step is not done and the connection records no service.
    expect(fake.overview().tracks[0]?.units[0]?.steps.find((s) => s.step === "messaging-service")?.status).toBe("NotStarted");
    if (code !== "service-already-adopted") expect(JSON.stringify(fake.connections()[0]?.config)).not.toContain("messagingServiceSid");
  });

  it("Managed_era_progress_shows_the_mode_switch_remedy_and_offers_no_connect", async () => {
    const { user } = await open({ connections: [active()], rows: [{ track: "SmsBrand", step: "messaging-service", status: "Done" }] }, { step: "own-service" });
    expect(railButton(/^3\. Choose messaging service, Needs attention$/)).toBeInTheDocument();
    expect(within(panel()).getAllByText(/Report it to engineering, because switching a live channel between modes/).length).toBeGreaterThan(0);
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await within(panel()).findByRole("table");
    expect(within(panel()).queryByRole("button", { name: /^Connect/ })).not.toBeInTheDocument();
  });

  it("Number_used_by_another_store_is_disabled", async () => {
    const { fake, user } = await open({ connections: [connected()], rows: adopted() }, { step: "own-number", store: north });
    // South uses the second number already.
    await fetch(new URL(`/ops/tenants/${tenantId}/onboarding/sms/adopt-number`, window.location.origin), {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ rooftopId: south, phoneNumberSid: "TestNumber0002" }),
    });
    await user.click(within(panel()).getByRole("button", { name: "Load the numbers" }));
    const table = await within(panel()).findByRole("table", { name: "Numbers of the dealer's messaging service" });
    const used = within(table).getByRole("button", { name: "Use this number (555) 010-0002 for Example North Store" });
    expect(used).toBeDisabled();
    expect(within(table).getByText("Already used by Example South Store.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(table).getByRole("button", { name: "Use this number (555) 010-0001 for Example North Store" }));
    const dialog = await screen.findByRole("dialog", { name: "Use (555) 010-0001 for Example North Store?" });
    expect(within(dialog).getByText(/Nothing is bought/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: "Use this number" }));
    expect(await within(panel()).findByText("Example North Store now texts from the chosen number.")).toBeInTheDocument();
    expect(writes(fake, "sms/adopt-number").at(-1)?.body).toEqual({ rooftopId: north, phoneNumberSid: "TestNumber0001" });
    await waitFor(() => {
      expect(within(panel()).getByText("Example North Store texts from (555) 010-0001.")).toBeInTheDocument();
    });
  });

  it("Drift_banner_offers_the_repair", async () => {
    const { fake, user } = await open({ connections: [connected()], rows: adopted("webhooks-changed", "ActionRequired") }, { step: "carrier-optout" });
    expect(screen.getByText(/^Choose messaging service: /)).toBeInTheDocument();
    expect(screen.getByText(/Connect the same service again there/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(screen.getByRole("button", { name: "Go to Choose messaging service" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Step 3: Choose messaging service" })).toHaveFocus();
    });
    // The button only opened the step: nothing was sent.
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);
    expect(within(panel()).getByText(/connect the same service again \(the row marked connected\)/)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    expect(await within(panel()).findByRole("button", { name: "Connect again Cedar texting" })).toBeInTheDocument();
  });

  it.each<[string, Partial<FakeOnboardingOptions>, RegExp, string | undefined]>([
    ["twilio-auth-failed", { connections: [connected({ status: "AuthFailed", lastError: "twilio-auth-failed" })], rows: adopted("twilio-auth-failed") }, /Enter working keys there/, "Go to Keys"],
    ["twilio-forbidden", { connections: [connected()], rows: adopted("twilio-forbidden") }, /Or enter working keys there/, "Go to Keys"],
    ["adopted-service-missing", { connections: [connected()], rows: adopted("adopted-service-missing", "ActionRequired") }, /cannot be swapped for another/, undefined],
  ])("Drift_banner_for_%s", async (_code, options, words, button) => {
    const { fake, user } = await open(options, { step: "carrier-optout" });
    expect(screen.getAllByText(words).length).toBeGreaterThan(0);
    if (button === undefined) {
      expect(screen.queryByRole("button", { name: /^Go to/ })).not.toBeInTheDocument();
      return;
    }
    await user.click(screen.getAllByRole("button", { name: button })[0] as HTMLElement);
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Step 2: Keys" })).toHaveFocus();
    });
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);
  });

  it("Campaign_not_approved_is_shown_as_information", async () => {
    const rows = adopted().map((r) => (r.step === "campaign" ? { ...r, lastError: "campaign-not-approved" } : r));
    await open({ connections: [connected()], rows }, { step: "carrier-optout" });
    expect(screen.getByText(/the dealer's campaign \(in Twilio\): /)).toBeInTheDocument();
    expect(screen.getAllByText(/The dealer must get the campaign approved in Twilio/).length).toBeGreaterThan(0);
  });

  it("Carrier_opt_out_has_bring_your_own_wording", async () => {
    const { user } = await open({ connections: [connected({ providerHandlesStopReply: true, config: { accountSid: sid, verifiedAccountRef: sid, messagingServiceSid: "TestService0001", providerHandlesStopReply: true } })], rows: adopted() }, { step: "carrier-optout" });
    expect(within(panel()).getByText(/switched off Twilio's own STOP replies/)).toBeInTheDocument();
    expect(panel()).not.toHaveTextContent("subaccount");
    expect(within(panel()).getByText(/The connection's setting now: Twilio answers STOP itself/)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    expect(await screen.findByText(/either the dealer has switched off Twilio's own STOP replies in their account/)).toBeInTheDocument();
  });

  it("Store_with_its_own_registration_gets_a_line_and_no_steps", async () => {
    await open({ connections: [connected()], rows: [...adopted(), { track: "SmsBrand", rooftopId: south, step: "business-profile", status: "NotStarted" }] }, { store: south });
    expect(screen.getByText(/Example South Store has its own texting registration. Setting that up in a dealer's own Twilio account is not done here/)).toBeInTheDocument();
    expect(screen.queryByText(/Choose number/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Register a store/ })).not.toBeInTheDocument();
  });

  it("Closed_dealer_is_read_only", async () => {
    await open({ connections: [draft()] }, { step: "own-keys", dealer: { status: "Closed" } });
    expect(within(panel()).queryByLabelText(/^Auth Token/)).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /Enter|Switch/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
