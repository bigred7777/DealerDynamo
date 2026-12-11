import { act, screen, waitFor, within } from "@testing-library/react";
import { HttpResponse } from "msw";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { markSessionEnded, markSessionStarted } from "../../../api/queryClient";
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
import { rereadTimeoutMs } from "../useProvisioningAction";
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
const replaced = (fake: { requests: OnboardingRequest[] }) => writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks);
/** The first confirmation always connects without replacing; the server's refusal leads to the second one, from a fresh row. */
async function connectThenConsent(user: UserEvent) {
  await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Connect the service" }));
  await screen.findByRole("button", { name: "Replace the webhooks and connect" });
  return screen.getByRole("dialog");
}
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

  it("A_failed_connections_read_before_saving_the_account_creates_nothing", async () => {
    const { fake, user } = await open();
    await user.type(within(panel()).getByRole("textbox", { name: /Account SID/ }), sid);
    await user.click(within(panel()).getByRole("button", { name: "Save the Twilio account" }));
    const dialog = await screen.findByRole("dialog");
    fake.answerWith("connections-list", () => problemResponse(403, "forbidden", "Not allowed."));
    await user.click(within(dialog).getByRole("button", { name: "Save the Twilio account" }));
    expect(await within(panel()).findByText("The dealer's connections could not be read, so nothing was created.")).toBeInTheDocument();
    expect(writes(fake, "connections")).toHaveLength(0);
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

  it("No_different_account_sid_for_a_connection_that_is_not_draft", async () => {
    // Final review O-m10: as on the email tab, only a Draft with no keys can be swapped.
    await open({ connections: [draft({ status: "AuthFailed" })] }, { step: "own-account" });
    expect(within(panel()).queryByRole("button", { name: "Use a different Account SID" })).not.toBeInTheDocument();
  });

  it("Key_fields_are_cleared_and_never_persisted", async () => {
    const logs = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const { app, fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    const token = within(panel()).getByLabelText(/^Auth Token/);
    expect(token).toHaveAttribute("type", "password");
    expect(token).toHaveAttribute("autocomplete", "new-password");
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveAttribute("type", "password");
    expect(within(panel()).getByLabelText(/^API key secret/)).toHaveAttribute("autocomplete", "new-password");
    expect(within(panel()).getByRole("textbox", { name: /API key SID/ })).toHaveAttribute("autocomplete", "off");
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
    // The retry carries the version the refusal answered with (it recorded the refusal), so it is not refused as stale. A connections
    // read from now on answers the old version, so only the refusal's ETag can pass.
    const recorded = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    expect(recorded).not.toBe(first?.ifMatch);
    fake.answerWith("connections-list", () => HttpResponse.json([draft()]));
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
    fake.answerWith("connections-list", () => HttpResponse.json([active()]));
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

  it("A_reload_that_fails_says_so_and_keeps_the_reload_offer", async () => {
    // Final review O-m3: never "Reloaded" after a failed read.
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    const current = fake.connections()[0];
    await fetch(new URL(`/ops/tenants/${tenantId}/connections/${current?.id ?? ""}/stop-reply`, window.location.origin), {
      method: "POST",
      headers: { "Content-Type": "application/json", "If-Match": `"${current?.rowVersion ?? ""}"` },
      body: JSON.stringify({ providerHandlesStopReply: true, reason: "Changed meanwhile" }),
    });
    await typeKeys(user, goodToken);
    await within(panel()).findByText("Someone changed this connection after you opened the form, so nothing was stored.");
    fake.answerWith("connections-list", () => problemResponse(503, "unavailable", "The service is unavailable."));
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(await within(panel()).findByText("The connection could not be read again. Try Reload again in a moment.")).toBeInTheDocument();
    expect(within(panel()).getByRole("button", { name: "Reload" })).toBeInTheDocument();
    expect(screen.queryByText("Reloaded. Enter the keys again.")).not.toBeInTheDocument();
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
    // Read once: returning to the browser tab re-reads the onboarding (always stale), but not the list.
    const reads = fake.reads();
    act(() => {
      Object.defineProperty(document, "visibilityState", { value: "hidden", configurable: true });
      window.dispatchEvent(new Event("visibilitychange"));
      Object.defineProperty(document, "visibilityState", { value: "visible", configurable: true });
      window.dispatchEvent(new Event("visibilitychange"));
    });
    await waitFor(() => {
      expect(fake.reads()).toBeGreaterThan(reads);
    });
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
    // Final review O-I2: the list as loaded is information only; the first press never replaces.
    expect(within(dialog).getByText(/^When the list was loaded, incoming texts go to crm.example.com and delivery results go to status.example.com\.$/)).toBeInTheDocument();
    expect(within(dialog).getByText(/you are told what it is and asked before it is replaced/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/Connecting replaces/)).not.toBeInTheDocument();
    expect(within(dialog).getByRole("button", { name: "Connect the service" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // Cancel sends nothing.
    await user.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(writes(fake, "sms/adopt-service")).toHaveLength(0);
    await user.click(within(panel()).getByRole("button", { name: "Connect Cedar texting" }));
    const consent = await connectThenConsent(user);
    expect(within(consent).getByText(/Now incoming texts go to crm.example.com and delivery results go to status.example.com. Connecting replaces those addresses/)).toBeInTheDocument();
    expect(within(consent).queryByText(/another DealerDynamo connection/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(consent).getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(replaced(fake)).toEqual([false, true]);
    expect(writes(fake, "sms/adopt-service")[1]?.body).toEqual({ rooftopId: null, messagingServiceSid: "TestService0001", replaceWebhooks: true });
    await waitFor(() => {
      expect(railButton(/^3\. Choose messaging service, Done$/)).toBeInTheDocument();
    });
  });

  it("Our_own_host_on_a_service_not_yet_ours_is_named_before_replacing", async () => {
    const services = [service({ inboundHost: fakeWebhookHost, statusHost: fakeWebhookHost, inboundOf: "another", statusOf: "another" })];
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const dialog = await connectThenConsent(user);
    const ours = within(dialog).getByText(/It may belong to another DealerDynamo connection/);
    expect(ours).toHaveTextContent(`Now incoming texts go to ${fakeWebhookHost} and delivery results go to ${fakeWebhookHost}, DealerDynamo's own address`);
    expect(ours).toHaveTextContent("that connection will stop receiving this service's incoming texts and delivery results, including STOP messages");
    await user.click(within(dialog).getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(replaced(fake)).toEqual([false, true]);
  });

  it.each<[string, Partial<TwilioServiceFixture>, RegExp, RegExp]>([
    [
      "incoming texts elsewhere, delivery results at DealerDynamo",
      { inboundHost: "crm.example.com", statusHost: fakeWebhookHost, statusOf: "another" },
      /^Now incoming texts go to crm\.example\.com\. Connecting replaces that address: that system stops receiving this service's incoming texts/,
      new RegExp(`^Now delivery results go to ${fakeWebhookHost.replace(/\./g, "\\.")}, DealerDynamo's own address.*will stop receiving this service's delivery results[.] Find out`),
    ],
    [
      "delivery results elsewhere, incoming texts at DealerDynamo",
      { inboundHost: fakeWebhookHost, inboundOf: "another", statusHost: "status.example.com" },
      /^Now delivery results go to status\.example\.com\. Connecting replaces that address: that system stops receiving this service's delivery results/,
      new RegExp(`^Now incoming texts go to ${fakeWebhookHost.replace(/\./g, "\\.")}, DealerDynamo's own address.*incoming texts, including STOP messages`),
    ],
  ])("Mixed_hosts_name_both_addresses: %s", async (_case, hosts, foreign, ours) => {
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services: [service(hosts)] } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const dialog = await connectThenConsent(user);
    expect(within(dialog).getByText(foreign)).toBeInTheDocument();
    expect(within(dialog).getByText(ours)).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(replaced(fake)).toEqual([false, true]);
  });

  it("The_second_confirmation_is_built_from_a_fresh_list", async () => {
    const { fake, user } = await open({ connections: [active()] }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const first = await screen.findByRole("dialog");
    expect(within(first).queryByText(/^Now /)).not.toBeInTheDocument();
    // Meanwhile the dealer points the service at their own system.
    const account = fake.twilioAccount(sid);
    const listed = account?.services?.[0];
    if (listed !== undefined) listed.inboundHost = "crm.example.com";
    await user.click(within(first).getByRole("button", { name: "Connect the service" }));
    const second = await screen.findByText(/^Now incoming texts go to crm\.example\.com\. Connecting replaces that address/);
    expect(second).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path === "sms/adoption")).toHaveLength(2);
    expect(writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks)).toEqual([false]);
    await user.click(screen.getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks)).toEqual([false, true]);
  });

  it("A_list_out_of_date_never_sends_a_replacement_for_the_address_it_shows", async () => {
    // Final review O-I2: the list read earlier names host A; the dealer has since pointed the service at host B. The first press sends
    // no consent, and the second confirmation names B, read again just now.
    const services = [service({ inboundHost: "crm-a.example.com" })];
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const first = await screen.findByRole("dialog");
    expect(within(first).getByText(/^When the list was loaded, incoming texts go to crm-a\.example\.com\.$/)).toBeInTheDocument();
    const listed = fake.twilioAccount(sid)?.services?.[0];
    if (listed !== undefined) listed.inboundHost = "crm-b.example.org";
    const consent = await connectThenConsent(user);
    expect(replaced(fake)).toEqual([false]);
    expect(within(consent).getByText(/^Now incoming texts go to crm-b\.example\.org\. Connecting replaces that address/)).toBeInTheDocument();
    expect(within(consent).queryByText(/crm-a\.example\.com/)).not.toBeInTheDocument();
    await user.click(within(consent).getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(replaced(fake)).toEqual([false, true]);
  });

  it("No_connect_is_offered_from_a_list_whose_last_read_failed", async () => {
    // Final review O-I2: a failed "Load the list again" keeps the old table on screen; it is not connected from.
    const services = [service({ inboundHost: "crm-a.example.com" })];
    const { fake, user } = await open({ connections: [active()], twilioAccounts: { [sid]: { authToken: goodToken, services } } }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    expect(await within(panel()).findByRole("button", { name: "Connect Cedar texting" })).toBeInTheDocument();
    fake.answerWith("sms/adoption", () => HttpResponse.error());
    await user.click(within(panel()).getByRole("button", { name: "Load the list again" }));
    expect(await within(panel()).findByText("The dealer's messaging services could not be read.")).toBeInTheDocument();
    expect(within(panel()).getByText(/^The table is from the last time the list could be read\./)).toBeInTheDocument();
    expect(within(panel()).getByRole("table", { name: "The dealer's messaging services" })).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Connect Cedar texting" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // A read that works again offers Connect again.
    fake.answerWith("sms/adoption", undefined);
    await user.click(within(panel()).getByRole("button", { name: "Load the list again" }));
    expect(await within(panel()).findByRole("button", { name: "Connect Cedar texting" })).toBeInTheDocument();
    expect(within(panel()).queryByText(/^The table is from the last time/)).not.toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service")).toEqual([]);
  });

  it("A_refusal_the_fresh_list_cannot_explain_offers_no_replace", async () => {
    const { fake, user } = await open({ connections: [active()] }, { step: "own-service" });
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    fake.answerWith("sms/adopt-service", () =>
      problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "webhooks-would-be-replaced", detail: "Hosts." }),
    );
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Connect the service" }));
    const changed = await screen.findByRole("dialog", { name: '"Cedar texting" was not connected' });
    expect(within(changed).getByText(/The service's webhooks changed since the list was loaded/)).toBeInTheDocument();
    expect(within(changed).queryByRole("button", { name: /Replace/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(changed).getByRole("button", { name: "Back to the list" }));
    expect(writes(fake, "sms/adopt-service")).toHaveLength(1);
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
    if (code === "service-already-adopted") expect(fake.connections()[0]?.config).toEqual({ accountSid: sid, verifiedAccountRef: sid, messagingServiceSid: "TestService0009" });
    else expect(JSON.stringify(fake.connections()[0]?.config)).not.toContain("messagingServiceSid");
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

  it("Closed_dealer_cannot_load_the_list_on_either_step", async () => {
    await open({ connections: [connected()], rows: adopted() }, { step: "own-service", dealer: { status: "Closed" } });
    expect(within(panel()).queryByRole("button", { name: /^Load/ })).not.toBeInTheDocument();
    server.resetHandlers();
  });

  it("Closed_dealer_cannot_load_the_numbers", async () => {
    await open({ connections: [connected()], rows: adopted() }, { step: "own-number", store: north, dealer: { status: "Closed" } });
    expect(within(panel()).queryByRole("button", { name: /^Load/ })).not.toBeInTheDocument();
  });

  it("Closed_dealer_is_read_only", async () => {
    await open({ connections: [draft()] }, { step: "own-keys", dealer: { status: "Closed" } });
    expect(within(panel()).queryByLabelText(/^Auth Token/)).not.toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /Enter|Switch/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Keys_are_not_the_mutations_variables_while_the_request_is_in_flight", async () => {
    const { app, fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    let inFlight: unknown[] = [];
    fake.answerWith("secret", () => {
      inFlight = app.queryClient.getMutationCache().getAll().map((m) => ({ status: m.state.status, variables: m.state.variables }));
      return problemResponse(400, "validation-failed", "The request is not valid.", { errors: { credentials: "twilio-auth-failed" } }, { ETag: '"AAAAAAAAB9E="' });
    });
    await typeKeys(user, goodToken, { sid: "test-key-1", secret: keySecret });
    expect(await within(panel()).findByText(/Twilio did not accept the keys/)).toBeInTheDocument();
    // The request carried the keys in its body only; the mutation running at that moment held the If-Match value and nothing else.
    expect(JSON.stringify(writes(fake, "secret")[0]?.body)).toContain(goodToken);
    expect(inFlight).toEqual([{ status: "pending", variables: `"${draft().rowVersion}"` }]);
    expect(JSON.stringify(inFlight)).not.toContain(goodToken);
    expect(JSON.stringify(inFlight)).not.toContain(keySecret);
  });

  it("Keys_with_no_answer_say_so_and_keep_nothing", async () => {
    const { app, fake, user } = await open({ connections: [draft()] }, { step: "own-keys" });
    fake.answerWith("secret", () => HttpResponse.error());
    await typeKeys(user, goodToken);
    expect(await within(panel()).findByText("We could not confirm whether the keys were saved.")).toBeInTheDocument();
    expect(within(panel()).getByText(/check the stored key shown here before you enter the keys again/)).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/^Auth Token/)).toHaveValue("");
    expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.state))).not.toContain(goodToken);
    expect(JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state))).not.toContain(goodToken);
    expect(document.body).not.toHaveTextContent(goodToken);
  });

  it("A_different_account_sid_cannot_switch_off_a_connection_that_got_keys_meanwhile", async () => {
    const { fake, user } = await open({ connections: [draft()] }, { step: "own-account" });
    await user.click(within(panel()).getByRole("button", { name: "Use a different Account SID" }));
    const dialog = await screen.findByRole("dialog", { name: "Use a different Account SID?" });
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Mistyped Account SID");
    // Meanwhile the dealer enters keys and staff switch the connection on.
    const id = draft().id;
    const put = await fetch(new URL(`/ops/tenants/${tenantId}/connections/${id}/secret`, window.location.origin), {
      method: "PUT",
      headers: { "Content-Type": "application/json", "If-Match": `"${draft().rowVersion}"` },
      body: JSON.stringify({ credentials: { twilioAuthToken: goodToken } }),
    });
    await fetch(new URL(`/ops/tenants/${tenantId}/connections/${id}/status`, window.location.origin), {
      method: "POST",
      headers: { "Content-Type": "application/json", "If-Match": put.headers.get("ETag") ?? "" },
      body: JSON.stringify({ status: "Active", reason: "Keys accepted" }),
    });
    await user.click(within(dialog).getByRole("button", { name: "Switch this one off" }));
    expect(await within(dialog).findByText("Someone changed this connection after you opened this window, so nothing was changed.")).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: "Reload" }));
    const explanation = await within(dialog).findByText(/Keys are now stored for this connection/);
    // The button the person was heading for is gone: focus goes to the explanation, and no "check it" line contradicts it.
    await waitFor(() => {
      expect(explanation).toHaveFocus();
    });
    expect(within(dialog).queryByText(/Reloaded/)).not.toBeInTheDocument();
    expect(within(dialog).queryByRole("button", { name: "Switch this one off" })).not.toBeInTheDocument();
    expect(within(dialog).queryByRole("textbox", { name: /Reason/ })).not.toBeInTheDocument();
    const disables = writes(fake, "connection-status").filter((r) => (r.body as { status: string }).status === "Disabled");
    expect(disables).toHaveLength(1);
    expect(fake.connections()[0]?.status).toBe("Active");
  });

  it("A_draft_whose_keys_twilio_refused_since_needs_attention_and_cannot_be_switched_on", async () => {
    await open({ connections: [draft({ secretVersion: 1, secretHint: "-one", config: { accountSid: sid, verifiedAccountRef: sid }, lastError: "twilio-auth-failed" })] }, { step: "own-keys" });
    expect(railButton(/^2\. Keys, Needs attention$/)).toBeInTheDocument();
    expect(within(panel()).getByText("Twilio refused the dealer's keys the last time it was asked. Enter working keys before switching the connection on.")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Switch the connection on" })).not.toBeInTheDocument();
    expect(within(panel()).queryByText(/The last keys entered were refused/)).not.toBeInTheDocument();
  });

  it("A_switch_on_refused_by_the_server_shows_its_message", async () => {
    const { fake, user } = await open({ connections: [draft({ secretVersion: 1, config: { accountSid: sid, verifiedAccountRef: sid } })] }, { step: "own-keys" });
    fake.answerWith("connection-status", () =>
      problemResponse(400, "validation-failed", "The request is not valid.", { errors: { status: "Set the connection's secret before activating it." } }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Switch the connection on" }));
    const dialog = await screen.findByRole("dialog");
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Keys accepted");
    await user.click(within(dialog).getByRole("button", { name: "Switch it on" }));
    expect(await within(dialog).findByText("Nothing was changed. Set the connection's secret before activating it.")).toBeInTheDocument();
  });

  it("Choose_number_list_error_points_to_keys", async () => {
    const { fake, user } = await open({ connections: [connected()], rows: adopted() }, { step: "own-number", store: north });
    fake.twilioRejectsKeys();
    await user.click(within(panel()).getByRole("button", { name: "Load the numbers" }));
    expect(await within(panel()).findByText("Twilio no longer accepts the dealer's keys, so the list could not be read.")).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Go to Keys" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Step 2: Keys" })).toHaveFocus();
    });
    await waitFor(() => {
      expect(railButton(/^2\. Keys, Needs attention$/)).toBeInTheDocument();
    });
  });

  it("Several_drifts_show_at_once", async () => {
    const rows = adopted("twilio-forbidden").map((r) => (r.step === "campaign" ? { ...r, lastError: "campaign-not-approved" } : r));
    await open({ connections: [connected({ status: "AuthFailed", lastError: "twilio-auth-failed" })], rows }, { step: "carrier-optout" });
    expect(screen.getByText(/^Keys: /)).toBeInTheDocument();
    expect(screen.getByText(/^Choose messaging service: /)).toBeInTheDocument();
    expect(screen.getByText(/^the dealer's campaign \(in Twilio\): /)).toBeInTheDocument();
    expect(screen.getByText("Texting stays live for now.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_connection_twilio_refused_shows_a_drift_while_the_step_is_clean", async () => {
    await open({ connections: [connected({ status: "AuthFailed", lastError: "twilio-auth-failed" })], rows: adopted() }, { step: "carrier-optout" });
    expect(screen.getByText(/^Keys: /)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Go to Keys" })).toBeInTheDocument();
  });

  it("Someone_else_saving_the_account_while_one_is_typed_is_said", async () => {
    const { app, user } = await open();
    await user.type(within(panel()).getByRole("textbox", { name: /Account SID/ }), "TestAccount0002");
    await fetch(new URL(`/ops/tenants/${tenantId}/connections`, window.location.origin), {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ provider: "Twilio", channel: "Sms", ownership: "Dealer", config: { accountSid: sid } }),
    });
    await act(async () => {
      await app.queryClient.invalidateQueries({ queryKey: ["tenants"] });
    });
    expect(await within(panel()).findByText(/Someone else saved the dealer's Twilio account while you were typing/)).toBeInTheDocument();
    expect(within(panel()).getByText(`Account SID: ${sid}`)).toBeInTheDocument();
  });

  it.each([
    ["Active", "Send a test text"],
    ["Suspended", undefined],
  ] as const)("Test_text_and_go_live_in_this_mode_for_a_%s_dealer", async (status, button) => {
    const rows: StepRowFixture[] = [
      ...adopted(),
      { track: "SmsBrand", step: "carrier-optout", status: "Done" },
      { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done", providerRef: "TestNumber0001" },
    ];
    const { fake, user } = await open({ connections: [connected()], rows, optedInNumbers: ["+15550100099"] }, { step: "test-send", store: north, dealer: { status } });
    if (button === undefined) {
      expect(within(panel()).queryByRole("button", { name: /Send/ })).not.toBeInTheDocument();
      expect(within(panel()).getAllByText(/Suspended/).length).toBeGreaterThan(0);
      return;
    }
    await user.type(within(panel()).getByRole("textbox", { name: /Phone number/ }), "+15550100099");
    await user.click(within(panel()).getByRole("button", { name: button }));
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Send the test text" }));
    await waitFor(() => {
      expect(railButton(/^6\. Test text, Waiting$/)).toBeInTheDocument();
    });
    fake.setStep({ track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    await waitFor(() => {
      expect(railButton(/^6\. Test text, Done$/)).toBeInTheDocument();
    });
    await user.click(railButton(/^7\. Go live/));
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    expect(await screen.findByRole("dialog", { name: /Put Example North Store live/ })).toBeInTheDocument();
  });

  it.each([
    ["Draft", "The dealer's Twilio connection is not switched on, so a test text would not be sent. Switch it on in the Keys step first."],
    ["AuthFailed", "Twilio no longer accepts the dealer's keys, so a test text would not be sent. Enter working keys in the Keys step first."],
  ] as const)("Test_text_is_not_offered_while_the_connection_is_%s", async (status, words) => {
    // Task 16: as the test email step does, the test text step says why nothing would be sent instead of offering a send that fails.
    const rows: StepRowFixture[] = [
      ...adopted(),
      { track: "SmsBrand", step: "carrier-optout", status: "Done" },
      { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done", providerRef: "TestNumber0001" },
    ];
    const { fake } = await open(
      { connections: [connected({ status, ...(status === "AuthFailed" ? { lastError: "twilio-auth-failed" } : {}) })], rows },
      { step: "test-send", store: north },
    );
    expect(await within(panel()).findByText(words)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /Send/ })).not.toBeInTheDocument();
    expect(writes(fake, "sms/test-send")).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  // ---- fix round 2: the consent rule and the re-read after a refusal ----

  it.each<[string, Partial<TwilioServiceFixture>, RegExp, RegExp]>([
    [
      "incoming texts elsewhere, delivery results at DealerDynamo",
      { inboundHost: "crm.example.com", statusHost: fakeWebhookHost, statusOf: "another" },
      /^Now incoming texts go to crm\.example\.com\./,
      /^Now delivery results go to hooks\.dealerdynamo\.example, DealerDynamo's own address\. It may belong to another DealerDynamo connection/,
    ],
    [
      "delivery results elsewhere, incoming texts at DealerDynamo",
      { inboundHost: fakeWebhookHost, inboundOf: "another", statusHost: "status.example.com" },
      /^Now delivery results go to status\.example\.com\./,
      /^Now incoming texts go to hooks\.dealerdynamo\.example, DealerDynamo's own address\. It may belong to another DealerDynamo connection/,
    ],
  ])("The_recorded_service_with_mixed_hosts_names_both_addresses: %s", async (_case, hosts, foreign, ours) => {
    const { fake, user } = await open(
      { connections: [connected()], rows: adopted("webhooks-changed", "ActionRequired"), twilioAccounts: { [sid]: { authToken: goodToken, services: [service(hosts)] } } },
      { step: "own-service" },
    );
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect again Cedar texting" }));
    const dialog = await connectThenConsent(user);
    expect(within(dialog).getByText(foreign)).toBeInTheDocument();
    expect(within(dialog).getByText(ours)).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: "Replace the webhooks and connect" }));
    expect(await within(panel()).findByText("The messaging service is connected. Choose a number for each store next.")).toBeInTheDocument();
    expect(replaced(fake)).toEqual([false, true]);
  });

  /** Loads the list (no addresses), then the dealer points the service at their own system, and the person connects: refused. */
  async function refusedAfterTheDealerChangedAnAddress(beforeConfirm: (fake: Awaited<ReturnType<typeof open>>["fake"]) => void) {
    const opened = await open({ connections: [active()] }, { step: "own-service" });
    const { fake, user } = opened;
    await user.click(within(panel()).getByRole("button", { name: "Load the dealer's messaging services" }));
    await user.click(await within(panel()).findByRole("button", { name: "Connect Cedar texting" }));
    const listed = fake.twilioAccount(sid)?.services?.[0];
    if (listed !== undefined) listed.inboundHost = "crm.example.com";
    beforeConfirm(fake);
    await user.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Connect the service" }));
    return opened;
  }

  it("A_re_read_that_fails_offers_no_replace: no answer", async () => {
    const { fake } = await refusedAfterTheDealerChangedAnAddress((f) => {
      f.answerWith("sms/adoption", () => HttpResponse.error());
    });
    const dialog = await screen.findByRole("dialog", { name: '"Cedar texting" was not connected' });
    expect(within(dialog).getByText("The list could not be read again. Nothing was connected.")).toBeInTheDocument();
    expect(within(dialog).getByText("The dealer's messaging services could not be read.")).toBeInTheDocument();
    expect(within(dialog).queryByRole("button", { name: /Replace/ })).not.toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks)).toEqual([false]);
  });

  it("A_re_read_that_fails_offers_no_replace: keys refused", async () => {
    const { fake } = await refusedAfterTheDealerChangedAnAddress((f) => {
      f.answerWith("sms/adoption", () => problemResponse(502, "provisioning-failed", "The provider call did not complete.", { reasonCode: "twilio-auth-failed" }));
    });
    const dialog = await screen.findByRole("dialog", { name: '"Cedar texting" was not connected' });
    expect(within(dialog).getByText("The list could not be read again. Nothing was connected.")).toBeInTheDocument();
    expect(within(dialog).getByText("Twilio no longer accepts the dealer's keys, so the list could not be read.")).toBeInTheDocument();
    expect(within(dialog).queryByRole("button", { name: /Replace/ })).not.toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service").map((r) => (r.body as { replaceWebhooks: boolean }).replaceWebhooks)).toEqual([false]);
  });

  it("A_service_gone_from_the_fresh_list_is_said_and_nothing_is_written", async () => {
    const { fake } = await refusedAfterTheDealerChangedAnAddress((f) => {
      f.answerWith("sms/adoption", () => HttpResponse.json({ services: [], truncated: false }));
    });
    const dialog = await screen.findByRole("dialog", { name: '"Cedar texting" was not connected' });
    expect(within(dialog).getByText(/The service is no longer in the dealer's Twilio account/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/webhooks changed/)).not.toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service")).toHaveLength(1);
  });

  it("A_service_missing_from_a_fresh_list_that_was_cut_short_is_not_called_gone", async () => {
    // Task 16: a list cut short does not show that the service left the dealer's account.
    const { fake } = await refusedAfterTheDealerChangedAnAddress((f) => {
      f.answerWith("sms/adoption", () => HttpResponse.json({ services: [], truncated: true }));
    });
    const dialog = await screen.findByRole("dialog", { name: '"Cedar texting" was not connected' });
    expect(within(dialog).getByText(/The service is not in the list read just now, so nothing was connected/)).toBeInTheDocument();
    expect(within(dialog).queryByText(/no longer in the dealer's Twilio account/)).not.toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service")).toHaveLength(1);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_re_read_that_does_not_land_in_30_seconds_offers_no_replace", async () => {
    // Final review O-m6: the list read again after the refusal is bounded.
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    try {
      const { fake } = await refusedAfterTheDealerChangedAnAddress((f) => {
        f.holdAdoptionList();
      });
      await waitFor(() => {
        expect(fake.requests.filter((r) => r.path === "sms/adoption")).toHaveLength(2);
      });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(rereadTimeoutMs);
      });
      const dialog = await screen.findByRole("dialog", { name: '"Cedar texting" was not connected' });
      expect(within(dialog).getByText("The list could not be read again. Nothing was connected.")).toBeInTheDocument();
      expect(within(dialog).queryByRole("button", { name: /Replace/ })).not.toBeInTheDocument();
      expect(replaced(fake)).toEqual([false]);
    } finally {
      vi.useRealTimers();
    }
  });

  it("A_replacement_is_not_sent_under_a_session_that_began_during_the_re_read", async () => {
    // Final review F-I1: the session of the first press holds for the replacement built from the re-read.
    let release: () => void = () => undefined;
    const { fake, user } = await refusedAfterTheDealerChangedAnAddress((f) => {
      release = f.holdAdoptionList();
    });
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/adoption")).toHaveLength(2);
    });
    act(() => {
      markSessionEnded();
      markSessionStarted();
    });
    release();
    await user.click(await screen.findByRole("button", { name: "Replace the webhooks and connect" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(replaced(fake)).toEqual([false]);
  });

  it("A_press_during_the_re_read_sends_nothing", async () => {
    let release: () => void = () => undefined;
    const { fake, user } = await refusedAfterTheDealerChangedAnAddress((f) => {
      release = f.holdAdoptionList();
    });
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.path === "sms/adoption")).toHaveLength(2);
    });
    const button = within(screen.getByRole("dialog")).getByRole("button", { name: /Connect the service|Working/ });
    expect(button).toHaveAttribute("aria-disabled", "true");
    await user.click(button);
    expect(writes(fake, "sms/adopt-service")).toHaveLength(1);
    release();
    expect(await screen.findByText(/^Now incoming texts go to crm\.example\.com\./)).toBeInTheDocument();
    expect(writes(fake, "sms/adopt-service")).toHaveLength(1);
  });
});
