import { screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { http, HttpResponse, type HttpHandler } from "msw";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { adminConnection, fakeAdminServer, fakeSessionId, liveSession, type AdminChannel, type AdminConnection, type FakeAdminOptions } from "../../../test/fixtures/admin";
import { fakeRooftopId, fakeServerNow } from "../../../test/fixtures/tenants";
import { problemResponse, testAntiforgeryToken } from "../../../test/handlers";
import { LocationProbe } from "../../../test/LocationProbe";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import { DealerKeysForm } from "./DealerKeysForm";
import { ProvidersPage } from "./ProvidersPage";

const tenantId = fakeMe.tenantId;
const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
// Obviously fake, and not shaped like any provider's real keys.
const goodToken = "not-a-real-token-1";
const badToken = "not-a-real-token-2";
const keySecret = "not-a-real-key-secret-1";
const sendGridKey = "not-a-real-sendgrid-key-1";

const channels = (sms: AdminChannel["accountMode"], email: AdminChannel["accountMode"], live = false): AdminChannel[] => [
  { channel: "Sms", accountMode: sms, live },
  { channel: "Email", accountMode: email, live },
];
const period = (key: string, value: string, rooftopId: string | null = null) => ({ key, value, rooftopId, effectiveFrom: "2026-01-01T00:00:00Z", effectiveTo: null });
const bothIncluded = [period("sms.included", "true"), period("email.included", "true")];
const fixedNow = () => fakeServerNow;
const draft = (n = 1, extra: Partial<AdminConnection> = {}) =>
  adminConnection(n, { status: "Draft", secretHint: null, secretSetAt: null, secretSetBy: null, lastVerifiedAt: null, ...extra });
const active = (n = 1, extra: Partial<AdminConnection> = {}) => adminConnection(n, extra);
const sendGrid = (n = 1, extra: Partial<AdminConnection> = {}) => draft(n, { channel: "Email", provider: "SendGrid", ...extra });
const secretPath = (c: AdminConnection) => `/api/admin/connections/${c.id}/secret`;

type Options = Omit<FakeAdminOptions, "tenantId">;

interface Write {
  method: string;
  path: string;
  ifMatch: string | null;
  body: unknown;
}

const stopRecording: (() => void)[] = [];
afterEach(() => {
  for (const stop of stopRecording.splice(0)) stop();
  vi.restoreAllMocks();
});

/** Every write that reached the network, with its If-Match header and body (the fake records neither). */
function recordWrites(): Write[] {
  const writes: Write[] = [];
  const listener = ({ request }: { request: Request }) => {
    if (request.method === "GET") return;
    const entry: Write = { method: request.method, path: new URL(request.url).pathname, ifMatch: request.headers.get("If-Match"), body: undefined };
    writes.push(entry);
    void request
      .clone()
      .text()
      .then((text) => {
        entry.body = text === "" ? undefined : JSON.parse(text);
      });
  };
  server.events.on("request:start", listener);
  stopRecording.push(() => {
    server.events.removeListener("request:start", listener);
  });
  return writes;
}

function Harness() {
  const [shown, setShown] = useState(true);
  return (
    <>
      <button
        type="button"
        onClick={() => {
          setShown((s) => !s);
        }}
      >
        {shown ? "Leave the page" : "Open the page"}
      </button>
      {shown && <ProvidersPage now={fixedNow} />}
    </>
  );
}

function renderPage(
  options: Options = {},
  { mode = "dealer", harness = false, before = [] }: { mode?: "dealer" | "viewAs"; harness?: boolean; before?: HttpHandler[] } = {},
) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    rooftops: [north, south],
    channels: channels("DealerOwned", "Managed"),
    entitlements: bothIncluded,
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  // Handlers that answer before the fake (they may fall through to it).
  server.use(...before);
  const writes = recordWrites();
  const locations: { location: string; state: unknown }[] = [];
  const content = (
    <main>
      <LocationProbe
        onLocation={(location, state) => {
          locations.push({ location, state });
        }}
      />
      {harness ? <Harness /> : <ProvidersPage now={fixedNow} />}
    </main>
  );
  const ui =
    mode === "dealer" ? (
      <DealerTestArea tenantId={tenantId}>{content}</DealerTestArea>
    ) : (
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
        {content}
      </ViewAsTestArea>
    );
  return { fake, writes, locations, user: userEvent.setup(), ...renderWithProviders(ui) };
}

const card = (name: string) => screen.getByRole("region", { name });
const texting = () => card("Texting: your own Twilio account");
const loaded = () => screen.findByRole("region", { name: /^Texting: / });
const group = (within0: HTMLElement, name: string) => within(within0).getByRole("group", { name });
const toasts = async () => within(await screen.findByRole("region", { name: "Notifications" }));
const puts = (writes: Write[]) => writes.filter((w) => w.method === "PUT");
const form = () => screen.getByRole("form", { name: /keys for/ });
const connectionReads = (fake: ReturnType<typeof fakeAdminServer>) => fake.requests.filter((r) => r.path === "/api/admin/connections").length;
/** Every "Code for support" line on the page. */
const supportCodes = () => screen.queryAllByText(/^Code for support: /).map((e) => e.textContent);

async function open(user: UserEvent, scope: HTMLElement = texting(), name: RegExp = /^(Enter|Replace) keys/) {
  await user.click(within(scope).getByRole("button", { name }));
  return form();
}

async function typeKeys(user: UserEvent, token: string, pair?: { sid: string; secret: string }) {
  const f = form();
  await user.type(within(f).getByLabelText(/^Auth Token/), token);
  // An empty value leaves that field as it is (the API key SID is kept after a refusal).
  if (pair !== undefined && pair.sid !== "") await user.type(within(f).getByRole("textbox", { name: /API key SID/ }), pair.sid);
  if (pair !== undefined && pair.secret !== "") await user.type(within(f).getByLabelText(/^API key secret/), pair.secret);
  await user.click(within(f).getByRole("button", { name: "Check and save the keys" }));
}

describe("Messaging providers", () => {
  it("No_key_entry_while_viewing_as_the_dealer", async () => {
    const { fake, queryClient } = renderPage({ connections: [draft(1), active(2, { rooftopId: north.rooftopId })] }, { mode: "viewAs" });
    await loaded();
    expect(screen.getAllByText("While staff are viewing as you, keys can't be entered or replaced here. Staff replace keys from the staff console.")).toHaveLength(2);
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
    expect(screen.queryByRole("form")).not.toBeInTheDocument();
    expect(document.querySelector("form, input, textarea")).toBeNull();
    // The rest of the page is there: the key's ending and the state, read with the impersonation headers.
    expect(within(group(texting(), "Example Motors North")).getByText("Key ending 1234")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method !== "GET")).toEqual([]);
    expect(fake.impersonatedRequests().length).toBeGreaterThan(0);
    expect(queryClient.getMutationCache().getAll()).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_keys_form_rendered_while_viewing_as_the_dealer_shows_only_the_note", () => {
    const fake = fakeAdminServer({ tenantId, caller: "operator", sessions: [liveSession(1)], connections: [draft(1)], channels: channels("DealerOwned", "Managed") });
    server.use(...fake.handlers);
    const onDone = vi.fn();
    renderWithProviders(
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
        <DealerKeysForm connection={draft(1)} sectionName="Your whole group" onDone={onDone} />
      </ViewAsTestArea>,
    );
    expect(screen.getByText(/keys can't be entered or replaced here/)).toBeInTheDocument();
    expect(document.querySelector("form, input, button")).toBeNull();
    expect(onDone).not.toHaveBeenCalled();
    expect(fake.requests).toEqual([]);
  });

  it("Key_fields_are_cleared_and_never_persisted", async () => {
    const logs = (["log", "info", "warn", "error", "debug", "trace"] as const).map((level) => vi.spyOn(console, level));
    const connection = draft(1);
    const { fake, writes, locations, queryClient, user } = renderPage({ connections: [connection] });
    await loaded();
    const f = await open(user);
    const token = within(f).getByLabelText(/^Auth Token/);
    expect(token).toHaveAttribute("type", "password");
    expect(token).toHaveAttribute("autocomplete", "new-password");
    expect(within(f).getByLabelText(/^API key secret/)).toHaveAttribute("type", "password");
    expect(within(f).getByLabelText(/^API key secret/)).toHaveAttribute("autocomplete", "new-password");
    expect(within(f).getByRole("textbox", { name: /API key SID/ })).toHaveAttribute("autocomplete", "off");
    expect(await axe(document.body)).toHaveNoViolations();

    const used: string[] = [];
    const nowhere = () => {
      for (const secret of used) {
        expect(document.body).not.toHaveTextContent(secret);
        expect(JSON.stringify(queryClient.getQueryCache().getAll().map((q) => q.state))).not.toContain(secret);
        expect(JSON.stringify(queryClient.getMutationCache().getAll().map((m) => m.state))).not.toContain(secret);
        expect(JSON.stringify(locations)).not.toContain(secret);
        expect(window.location.href).not.toContain(secret);
        for (const storage of [localStorage, sessionStorage]) {
          const stored = Array.from({ length: storage.length }, (_, i) => `${storage.key(i) ?? ""}=${storage.getItem(storage.key(i) ?? "") ?? ""}`);
          expect(stored.join("\n")).not.toContain(secret);
        }
        for (const spy of logs) expect(JSON.stringify(spy.mock.calls)).not.toContain(secret);
      }
    };
    const emptied = (sid = "") => {
      expect(within(form()).getByLabelText(/^Auth Token/)).toHaveValue("");
      expect(within(form()).getByLabelText(/^API key secret/)).toHaveValue("");
      expect(within(form()).getByRole("textbox", { name: /API key SID/ })).toHaveValue(sid);
    };

    // 1. Refused with a code. While the request is at the server, the mutation holds the connection and the If-Match, nothing else.
    fake.refuseNextKeys("twilio-auth-failed");
    const held = fake.hold("PUT", secretPath(connection));
    used.push(badToken, keySecret);
    const typing = typeKeys(user, badToken, { sid: "SIDNOTREAL1", secret: keySecret });
    await held.arrived;
    const inFlight = queryClient.getMutationCache().getAll().map((m) => ({ status: m.state.status, variables: m.state.variables }));
    expect(inFlight).toEqual([{ status: "pending", variables: { connectionId: connection.id, ifMatch: `"${connection.rowVersion ?? ""}"` } }]);
    nowhere();
    held.release();
    await typing;
    expect(await within(form()).findByText("Twilio did not accept these keys.")).toBeInTheDocument();
    expect(JSON.stringify(puts(writes)[0]?.body)).toContain(badToken);
    emptied("SIDNOTREAL1");
    nowhere();
    // The form is still open, and the mutation let go of its run: nothing of it stays in the mutation cache.
    await waitFor(() => {
      expect(queryClient.getMutationCache().getAll()).toEqual([]);
    });

    // 2. 412: someone changed the connection.
    server.use(http.put(secretPath(connection), () => problemResponse(412, "precondition-failed", "The resource was changed by someone else."), { once: true }));
    used.push(goodToken);
    await typeKeys(user, goodToken, { sid: "", secret: keySecret });
    expect(await within(form()).findByText("This connection changed since you opened the form, so nothing was saved.")).toBeInTheDocument();
    emptied("SIDNOTREAL1");
    nowhere();
    await user.click(within(form()).getByRole("button", { name: "Reload" }));
    expect(await within(form()).findByText("Reloaded. Enter the keys again.")).toBeInTheDocument();

    // 3. No answer.
    server.use(http.put(secretPath(connection), () => HttpResponse.error(), { once: true }));
    await typeKeys(user, goodToken, { sid: "", secret: keySecret });
    expect(await within(form()).findByText("We could not confirm whether your keys were saved.")).toBeInTheDocument();
    emptied("SIDNOTREAL1");
    nowhere();

    // 4. Accepted: the form closes, and opening it again shows empty fields.
    await user.clear(within(form()).getByRole("textbox", { name: /API key SID/ }));
    await typeKeys(user, goodToken);
    expect((await toasts()).getByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("form")).not.toBeInTheDocument();
    });
    nowhere();
    await open(user);
    emptied();
    await waitFor(() => {
      expect(queryClient.getMutationCache().getAll()).toEqual([]);
    });
    nowhere();
  });

  it("Rejected_key_shows_the_dealers_words_and_retry_uses_the_new_etag", async () => {
    const connection = draft(1);
    const { fake, writes, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    fake.refuseNextKeys("twilio-key-scope-missing");
    const before = connectionReads(fake);
    await typeKeys(user, badToken, { sid: "SIDNOTREAL1", secret: keySecret });
    const banner = await within(form()).findByText("Your Twilio API key is not allowed to read your phone numbers or messaging services.");
    expect(banner).toBeInTheDocument();
    // Once the connections are read again (the refusal is now the connection's lastErrorCode), the refusal is still said once.
    await waitFor(() => {
      expect(connectionReads(fake)).toBeGreaterThan(before);
    });
    await appSettled();
    expect(fake.connections()[0]?.lastErrorCode).toBe("twilio-key-scope-missing");
    expect(supportCodes()).toEqual(["Code for support: twilio-key-scope-missing"]);
    expect(within(form()).getByText(/Create a Standard API key in Twilio/)).toBeInTheDocument();
    expect(within(form()).getByText("Nothing was saved. Any keys saved before stay in use.")).toBeInTheDocument();
    expect(within(form()).getByText("Code for support: twilio-key-scope-missing")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByText("Code for support: twilio-key-scope-missing").closest("[tabindex='-1']")).toHaveFocus();
    });
    expect(await axe(document.body)).toHaveNoViolations();
    const recorded = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    expect(recorded).not.toBe(puts(writes)[0]?.ifMatch);
    await typeKeys(user, goodToken, { sid: "", secret: keySecret });
    expect(await (await toasts()).findByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    expect(puts(writes)[1]?.ifMatch).toBe(recorded);
  });

  it("A_provider_status_code_is_said_in_plain_words_with_its_code_for_support_only", async () => {
    const { fake, user } = renderPage({ connections: [draft(1)] });
    await loaded();
    await open(user);
    fake.refuseNextKeys("twilio-http-400");
    const before = connectionReads(fake);
    await typeKeys(user, badToken);
    expect(await within(form()).findByText("Twilio refused the check for a reason we did not expect.")).toBeInTheDocument();
    expect(within(form()).getByText("Code for support: twilio-http-400")).toBeInTheDocument();
    expect(form().textContent.match(/400/g)).toHaveLength(1);
    // The list now says provider-error for it: while the form is open only the form's code is shown.
    await waitFor(() => {
      expect(connectionReads(fake)).toBeGreaterThan(before);
    });
    await appSettled();
    expect(supportCodes()).toEqual(["Code for support: twilio-http-400"]);
    // Closed, the section shows the stored problem again.
    await user.click(within(form()).getByRole("button", { name: "Cancel" }));
    expect(await within(group(texting(), "Your whole group")).findByText("Code for support: provider-error")).toBeInTheDocument();
    expect(supportCodes()).toEqual(["Code for support: provider-error"]);
  });

  it("Account_changed_is_explained", async () => {
    const connection = active(1);
    const { fake, writes, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    fake.nextKeysFromAnotherAccount();
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("These keys belong to a different Twilio account from the one already connected.")).toBeInTheDocument();
    expect(within(form()).getByText(/Use keys from the connected account. To move to another account, contact DealerDynamo./)).toBeInTheDocument();
    expect(within(form()).getByText("Code for support: account-changed")).toBeInTheDocument();
    const recorded = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    await typeKeys(user, goodToken);
    expect(await (await toasts()).findByText("Your Twilio keys were accepted and are in use.")).toBeInTheDocument();
    expect(puts(writes)[1]?.ifMatch).toBe(recorded);
  });

  it("Stale_connection_is_re_read", async () => {
    const connection = draft(1);
    const { fake, writes, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    const reads = () => fake.requests.filter((r) => r.path === "/api/admin/connections").length;
    const before = reads();
    server.use(http.put(secretPath(connection), () => problemResponse(412, "precondition-failed", "The resource was changed by someone else."), { once: true }));
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("This connection changed since you opened the form, so nothing was saved.")).toBeInTheDocument();
    await waitFor(() => {
      expect(reads()).toBeGreaterThan(before);
    });
    await user.click(within(form()).getByRole("button", { name: "Reload" }));
    expect(await within(form()).findByText("Reloaded. Enter the keys again.")).toBeInTheDocument();
    await typeKeys(user, goodToken);
    expect(await (await toasts()).findByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    expect(puts(writes)).toHaveLength(2);
  });

  it("A_stale_refusal_is_announced_once_when_the_re_read_lands", async () => {
    const connection = draft(1);
    const { fake, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    // Someone else changes the connection; the page has not read it yet, so the next save is refused 412 and the re-read brings it.
    fake.refuseNextKeys("provider-unreachable");
    await fetch(new URL(secretPath(connection), window.location.origin), {
      method: "PUT",
      headers: { "Content-Type": "application/json", "If-Match": `"${connection.rowVersion ?? ""}"`, "X-CSRF-TOKEN": testAntiforgeryToken },
      body: JSON.stringify({ credentials: { twilioAuthToken: "not-a-real-token-elsewhere" } }),
    });
    const before = connectionReads(fake);
    await typeKeys(user, goodToken);
    const alert = await within(form()).findByRole("alert");
    expect(alert).toHaveTextContent("This connection changed since you opened the form, so nothing was saved.");
    await waitFor(() => {
      expect(connectionReads(fake)).toBeGreaterThan(before);
    });
    await appSettled();
    const polite = [...document.querySelectorAll('[aria-live="polite"]')].map((e) => e.textContent).join(" | ");
    expect(polite).not.toMatch(/changed since you opened/);
    expect(within(form()).getAllByText(/changed since you opened the form/)).toHaveLength(1);
  });

  it("A_missing_if_match_answer_is_handled_as_a_changed_connection", async () => {
    const connection = draft(1);
    const { user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    server.use(http.put(secretPath(connection), () => problemResponse(428, "precondition-required", "This update needs an If-Match header."), { once: true }));
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("This connection changed since you opened the form, so nothing was saved.")).toBeInTheDocument();
  });

  it("Stored_key_shows_its_ending_only", async () => {
    renderPage({ connections: [active(1, { secretHint: "4f2a", secretSetBy: "Dana Example" }), active(2, { rooftopId: north.rooftopId, secretSetBy: "DealerDynamo staff", secretHint: "****" })] });
    await loaded();
    const whole = group(texting(), "Your whole group");
    expect(within(whole).getByText("Key ending 4f2a")).toBeInTheDocument();
    expect(within(whole).getByText("Last changed 1 Dec 2026 by Dana Example")).toBeInTheDocument();
    expect(within(whole).getByText("DealerDynamo set up this connection.")).toBeInTheDocument();
    expect(within(whole).queryByText(/Account SID/)).not.toBeInTheDocument();
    expect(within(whole).queryByText(/by you/)).not.toBeInTheDocument();
    const store = group(texting(), "Example Motors North");
    expect(within(store).getByText("Key saved (too short to show its ending)")).toBeInTheDocument();
    expect(within(store).getByText("Last changed 1 Dec 2026 by DealerDynamo staff")).toBeInTheDocument();
    expect(within(whole).queryByLabelText(/^Auth Token/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Managed_channel_has_no_keys", async () => {
    renderPage({ channels: channels("Managed", "Managed", true), connections: [adminConnection(1, { ownership: "Managed", secretHint: null, rowVersion: null })] });
    const email = await screen.findByRole("region", { name: "Email: managed by DealerDynamo" });
    expect(within(email).getByText("DealerDynamo runs this account for you, so there are no keys to enter.")).toBeInTheDocument();
    expect(within(email).getByText("Email is live.")).toBeInTheDocument();
    expect(within(email).getByText("Live")).toBeInTheDocument();
    expect(within(email).getByText("Want to use your own provider? That is part of your contract. Ask DealerDynamo.")).toBeInTheDocument();
    const sms = card("Texting: managed by DealerDynamo");
    expect(within(sms).queryByRole("button")).not.toBeInTheDocument();
    expect(screen.queryByRole("group")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_channel_not_in_the_contract_says_so_and_nothing_about_going_live", async () => {
    // Only email is in the contract: texting is not, at the group or at any store.
    renderPage({ channels: channels("Managed", "Managed"), entitlements: [period("email.included", "true")], connections: [] });
    const sms = await screen.findByRole("region", { name: "Texting" });
    expect(within(sms).getByText("Not in your contract")).toBeInTheDocument();
    expect(within(sms).getByText("Texting is not in your contract, so there is nothing to set up.")).toBeInTheDocument();
    expect(within(sms).queryByText(/goes live|Not live|own provider/)).not.toBeInTheDocument();
    expect(within(sms).queryByRole("link")).not.toBeInTheDocument();
    const email = card("Email: managed by DealerDynamo");
    expect(within(email).getByText("Email goes live at each store when its onboarding finishes.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_channel_in_the_contract_at_one_store_only_is_not_said_to_be_outside_it", async () => {
    renderPage({ channels: channels("Managed", "Managed"), entitlements: [period("sms.included", "true", south.rooftopId), period("email.included", "true")], connections: [] });
    const sms = await screen.findByRole("region", { name: "Texting: managed by DealerDynamo" });
    expect(within(sms).queryByText(/not in your contract/i)).not.toBeInTheDocument();
  });

  it("While_the_contract_is_read_or_cannot_be_read_a_managed_channel_claims_neither", async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    renderPage(
      { channels: channels("Managed", "Managed"), connections: [] },
      {
        before: [
          http.get("/api/admin/entitlements", async () => {
            await held;
            return undefined;
          }),
        ],
      },
    );
    const sms = await screen.findByRole("region", { name: "Texting: managed by DealerDynamo" });
    expect(within(sms).getByText("Checking your contract.")).toBeInTheDocument();
    expect(within(sms).queryByText(/not in your contract|goes live|Not live/i)).not.toBeInTheDocument();
    release();
    expect(await within(sms).findByText("Texting goes live at each store when its onboarding finishes.")).toBeInTheDocument();
  });

  it("A_contract_that_cannot_be_read_is_said_plainly", async () => {
    renderPage(
      { channels: channels("Managed", "Managed"), connections: [] },
      { before: [http.get("/api/admin/entitlements", () => problemResponse(503, "service-unavailable", "Unavailable"))] },
    );
    const sms = await screen.findByRole("region", { name: "Texting: managed by DealerDynamo" });
    expect(await within(sms).findByText("We could not check your contract just now.")).toBeInTheDocument();
    expect(within(sms).queryByText(/not in your contract|goes live|Not live/i)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Own_channel_without_a_connection_says_it_is_being_set_up", async () => {
    renderPage({ channels: channels("DealerOwned", "DealerOwned"), connections: [draft(1)] });
    const email = await screen.findByRole("region", { name: "Email: your own SendGrid account" });
    expect(within(email).getByText("Being set up")).toBeInTheDocument();
    expect(within(email).getByText("DealerDynamo is setting up the connection. You will be able to enter your keys here.")).toBeInTheDocument();
    expect(within(email).queryByRole("button")).not.toBeInTheDocument();
  });

  it("Each_state_has_its_pill_in_words_and_a_refused_replacement_keeps_the_earlier_keys", async () => {
    renderPage({
      connections: [
        draft(1),
        active(2, { rooftopId: north.rooftopId, lastErrorCode: "twilio-key-scope-missing" }),
        active(3, { rooftopId: south.rooftopId, status: "AuthFailed", lastErrorCode: "twilio-auth-failed" }),
      ],
    });
    await loaded();
    expect(within(group(texting(), "Your whole group")).getByText("Keys needed")).toBeInTheDocument();
    const replaced = group(texting(), "Example Motors North");
    expect(within(replaced).getByText("Keys verified")).toBeInTheDocument();
    expect(within(replaced).getByText("Your last keys were not accepted. The keys saved before stay in use.")).toBeInTheDocument();
    const stopped = group(texting(), "Example Motors South");
    expect(within(stopped).getByText("Keys not working")).toBeInTheDocument();
    expect(within(stopped).getByText(/Twilio stopped accepting your saved keys, so texting through this connection is paused./)).toBeInTheDocument();
    expect(within(stopped).getByRole("button", { name: /^Replace keys/ })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("First_keys_on_a_draft_connection_say_who_switches_it_on", async () => {
    const { fake, user } = renderPage({ connections: [draft(1)] });
    await loaded();
    await open(user);
    await typeKeys(user, goodToken);
    expect(await (await toasts()).findByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    const whole = group(texting(), "Your whole group");
    expect(await within(whole).findByText("Waiting for DealerDynamo to switch this on")).toBeInTheDocument();
    expect(within(whole).getByText("Key ending en-1")).toBeInTheDocument();
    expect(fake.connections()[0]?.status).toBe("Draft");
    await waitFor(() => {
      expect(within(whole).getByRole("button", { name: /^Replace keys/ })).toHaveFocus();
    });
  });

  it("Keys_that_stopped_working_say_texting_works_again", async () => {
    const { user } = renderPage({ connections: [active(1, { status: "AuthFailed", lastErrorCode: "twilio-auth-failed" })] });
    await loaded();
    await open(user);
    await typeKeys(user, goodToken);
    expect(await (await toasts()).findByText("Your Twilio keys were accepted. Texting through this connection works again.")).toBeInTheDocument();
    expect(await within(group(texting(), "Your whole group")).findByText("Keys verified")).toBeInTheDocument();
  });

  it("Sendgrid_form_lists_the_eight_permissions", async () => {
    const { writes, user } = renderPage({ channels: channels("Managed", "DealerOwned"), connections: [sendGrid(1)] });
    const email = await screen.findByRole("region", { name: "Email: your own SendGrid account" });
    const f = await open(user, email, /^Enter keys/);
    const table = within(f).getByRole("table", { name: "The permissions your SendGrid API key needs" });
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
    expect(within(table).getByText("to set up your sending domain")).toBeInTheDocument();
    expect(f).not.toHaveTextContent(/24 hours/);
    const key = within(f).getByLabelText(/^API key/);
    expect(key).toHaveAttribute("type", "password");
    expect(key).toHaveAttribute("autocomplete", "new-password");
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(key, sendGridKey);
    await user.click(within(f).getByRole("button", { name: "Check and save the keys" }));
    expect(await (await toasts()).findByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    expect(puts(writes)[0]?.body).toEqual({ credentials: { sendGridApiKey: sendGridKey } });
  });

  it("Twilio_advice_says_the_24_hours_truthfully", async () => {
    const { user } = renderPage({ connections: [active(1)] });
    await loaded();
    const f = await open(user);
    expect(within(f).getByText(/DealerDynamo still accepts texts and delivery reports Twilio signed with the previous one for 24 hours/)).toBeInTheDocument();
    expect(within(f).getByText(/Sending uses the new keys at once/)).toBeInTheDocument();
    expect(f).not.toHaveTextContent(/keeps working/);
  });

  it("No_answer_keeps_nothing_and_says_so", async () => {
    const connection = draft(1);
    const { fake, queryClient, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    const reads = () => fake.requests.filter((r) => r.path === "/api/admin/connections").length;
    const before = reads();
    server.use(http.put(secretPath(connection), () => HttpResponse.error(), { once: true }));
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("We could not confirm whether your keys were saved.")).toBeInTheDocument();
    expect(within(form()).getByText(/check the key ending shown here before you enter the keys again/)).toBeInTheDocument();
    expect(within(form()).getByLabelText(/^Auth Token/)).toHaveValue("");
    await waitFor(() => {
      expect(reads()).toBeGreaterThan(before);
    });
    expect(JSON.stringify(queryClient.getMutationCache().getAll().map((m) => m.state))).not.toContain(goodToken);
    expect(document.body).not.toHaveTextContent(goodToken);
  });

  it("A_background_read_showing_a_new_version_holds_save_and_reload_clears_the_secrets", async () => {
    const connection = draft(1);
    const { fake, writes, queryClient, user } = renderPage({ connections: [connection] });
    await loaded();
    const f = await open(user);
    await user.type(within(f).getByLabelText(/^Auth Token/), goodToken);
    // Someone else's change (here: a refused entry elsewhere) gives the connection a new version; the page reads it in the background.
    fake.refuseNextKeys("provider-unreachable");
    await fetch(new URL(secretPath(connection), window.location.origin), {
      method: "PUT",
      headers: { "Content-Type": "application/json", "If-Match": `"${connection.rowVersion ?? ""}"`, "X-CSRF-TOKEN": testAntiforgeryToken },
      body: JSON.stringify({ credentials: { twilioAuthToken: "not-a-real-token-elsewhere" } }),
    });
    const elsewhere = `"${fake.connections()[0]?.rowVersion ?? ""}"`;
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    // The words are in the banner and, once, in the page's polite announcer.
    expect(await within(form()).findAllByText("This connection changed since you opened the form.")).toHaveLength(2);
    // The form is still open, with what was typed, and Save sends nothing.
    expect(within(form()).getByLabelText(/^Auth Token/)).toHaveValue(goodToken);
    const sent = puts(writes).length;
    await user.click(within(form()).getByRole("button", { name: "Check and save the keys" }));
    expect(puts(writes)).toHaveLength(sent);
    await user.click(within(form()).getByRole("button", { name: "Reload" }));
    expect(await within(form()).findByText("Reloaded. Enter the keys again.")).toBeInTheDocument();
    expect(within(form()).getByLabelText(/^Auth Token/)).toHaveValue("");
    await typeKeys(user, goodToken);
    expect(await (await toasts()).findByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    expect(puts(writes).at(-1)?.ifMatch).toBe(elsewhere);
  });

  it("A_connection_gone_from_the_list_keeps_the_open_form_and_sends_nothing", async () => {
    const connection = draft(1);
    const { writes, queryClient, user } = renderPage({ connections: [connection] });
    await loaded();
    const f = await open(user);
    await user.type(within(f).getByLabelText(/^Auth Token/), goodToken);
    server.use(http.get("/api/admin/connections", () => HttpResponse.json([])));
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(await within(form()).findAllByText("This connection can no longer take keys here.")).toHaveLength(2);
    await user.click(within(form()).getByRole("button", { name: "Check and save the keys" }));
    expect(puts(writes)).toEqual([]);
    await user.click(within(form()).getByRole("button", { name: "Close" }));
    await waitFor(() => {
      expect(screen.queryByRole("form")).not.toBeInTheDocument();
    });
  });

  it("Closing_a_form_whose_connection_was_switched_off_moves_focus_to_its_heading_and_nothing_takes_it_later", async () => {
    const connection = draft(1);
    const { queryClient, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    server.use(http.get("/api/admin/connections", () => HttpResponse.json([{ ...connection, status: "Disabled" }])));
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(await within(form()).findAllByText("This connection can no longer take keys here.")).toHaveLength(2);
    await user.click(within(form()).getByRole("button", { name: "Close" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Your whole group" })).toHaveFocus();
    });
    // Switched on again later: its button comes back, and does not take focus by itself.
    server.use(http.get("/api/admin/connections", () => HttpResponse.json([connection])));
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    const button = await within(texting()).findByRole("button", { name: /^Enter keys/ });
    await appSettled();
    expect(button).not.toHaveFocus();
  });

  it("Closing_a_form_whose_connection_has_gone_moves_focus_to_the_card_heading", async () => {
    const connection = draft(1);
    const { queryClient, user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    server.use(http.get("/api/admin/connections", () => HttpResponse.json([])));
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(await within(form()).findAllByText("This connection can no longer take keys here.")).toHaveLength(2);
    await user.click(within(form()).getByRole("button", { name: "Close" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 2, name: "Texting: your own Twilio account" })).toHaveFocus();
    });
    server.use(http.get("/api/admin/connections", () => HttpResponse.json([connection])));
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    const button = await within(texting()).findByRole("button", { name: /^Enter keys/ });
    await appSettled();
    expect(button).not.toHaveFocus();
  });

  it("Disabled_connection_has_no_key_entry", async () => {
    renderPage({ connections: [active(1, { status: "Disabled" })] });
    await loaded();
    const whole = group(texting(), "Your whole group");
    expect(within(whole).getByText("Switched off")).toBeInTheDocument();
    expect(within(whole).getByText("DealerDynamo switched this connection off. Contact DealerDynamo if it should be on.")).toBeInTheDocument();
    expect(within(whole).queryByRole("button")).not.toBeInTheDocument();
  });

  it("A_second_connection_in_one_store_is_named_as_such", async () => {
    renderPage({ connections: [active(1, { rooftopId: north.rooftopId }), draft(2, { rooftopId: north.rooftopId })] });
    await loaded();
    expect(group(texting(), "Example Motors North")).toBeInTheDocument();
    expect(within(group(texting(), "Example Motors North, second connection")).getByText("Keys needed")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_double_press_sends_one_request", async () => {
    const connection = draft(1);
    const { fake, writes, user } = renderPage({ connections: [connection] });
    await loaded();
    const f = await open(user);
    const held = fake.hold("PUT", secretPath(connection));
    await user.type(within(f).getByLabelText(/^Auth Token/), goodToken);
    await user.click(within(f).getByRole("button", { name: "Check and save the keys" }));
    await held.arrived;
    await user.click(within(f).getByRole("button", { name: "Check and save the keys" }));
    await user.type(within(f).getByLabelText(/^Auth Token/), "{Enter}");
    expect(within(f).getByText(/Checking the keys with Twilio/)).toBeInTheDocument();
    held.release();
    expect(await (await toasts()).findByText("Your keys were accepted. DealerDynamo will switch this on.")).toBeInTheDocument();
    expect(puts(writes)).toHaveLength(1);
  });

  it("Leaving_while_the_check_runs_says_only_the_outcome", async () => {
    const connection = active(1);
    const { fake, user } = renderPage({ connections: [connection] }, { harness: true });
    await loaded();
    const f = await open(user);
    const held = fake.hold("PUT", secretPath(connection));
    await user.type(within(f).getByLabelText(/^Auth Token/), goodToken);
    await user.click(within(f).getByRole("button", { name: "Check and save the keys" }));
    await held.arrived;
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    held.release();
    const region = await toasts();
    expect(await region.findByText("Your Twilio keys were accepted.")).toBeInTheDocument();
    expect(region.queryByText(/ending/)).not.toBeInTheDocument();
    expect(screen.queryByRole("form")).not.toBeInTheDocument();
  });

  it("A_late_refusal_after_leaving_says_only_that_nothing_was_saved", async () => {
    const connection = active(1);
    const { fake, user } = renderPage({ connections: [connection] }, { harness: true });
    await loaded();
    const f = await open(user);
    fake.refuseNextKeys("twilio-auth-failed");
    const held = fake.hold("PUT", secretPath(connection));
    await user.type(within(f).getByLabelText(/^Auth Token/), goodToken);
    await user.click(within(f).getByRole("button", { name: "Check and save the keys" }));
    await held.arrived;
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    held.release();
    expect(await (await toasts()).findByText("Your Twilio keys were not saved. Open Messaging providers to see why.")).toBeInTheDocument();
  });

  it("Refusals_without_a_code_and_access_refusals_are_explained", async () => {
    const connection = draft(1);
    const { fake, user } = renderPage({ connections: [connection], twilioWithoutAccountSid: [connection.id] });
    await loaded();
    await open(user);
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("DealerDynamo has not finished setting up this connection, so your keys cannot be checked yet.")).toBeInTheDocument();
    server.use(
      http.put(secretPath(connection), () => problemResponse(403, "forbidden", "Staff cannot enter a dealer's provider keys."), { once: true }),
    );
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("You cannot enter keys here right now.")).toBeInTheDocument();
    expect(within(form()).getByLabelText(/^Auth Token/)).toHaveValue("");
    server.use(http.put(secretPath(connection), () => problemResponse(403, "tenant-access-denied", "Access denied."), { once: true }));
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("You cannot enter keys here right now.")).toBeInTheDocument();
    expect(fake.connections()[0]?.secretHint).toBeNull();
  });

  it("A_collision_back_to_active_is_explained", async () => {
    const { fake, user } = renderPage({ connections: [active(1, { status: "AuthFailed", lastErrorCode: "twilio-auth-failed" })] });
    await loaded();
    await open(user);
    fake.nextKeysCollide();
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("Another connection is in the way, so these keys cannot be used yet.")).toBeInTheDocument();
  });

  it("A_field_refused_by_its_shape_is_marked", async () => {
    const connection = draft(1);
    const { user } = renderPage({ connections: [connection] });
    await loaded();
    await open(user);
    server.use(
      http.put(
        secretPath(connection),
        () => problemResponse(400, "validation-failed", "The request is not valid.", { errors: { "credentials.twilioAuthToken": "Must not be blank." } }),
        { once: true },
      ),
    );
    await typeKeys(user, goodToken);
    expect(await within(form()).findByText("Correct the fields marked with a problem, then enter the keys again.")).toBeInTheDocument();
    expect(within(form()).getByText("Check this value and enter it again.")).toBeInTheDocument();
  });

  it("Cancel_closes_the_form_and_returns_focus_to_its_button", async () => {
    const { user } = renderPage({ connections: [active(1)] });
    await loaded();
    const f = await open(user);
    await waitFor(() => {
      expect(within(f).getByLabelText(/^Auth Token/)).toHaveFocus();
    });
    await user.type(within(f).getByLabelText(/^Auth Token/), goodToken);
    await user.click(within(f).getByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(within(texting()).getByRole("button", { name: /^Replace keys/ })).toHaveFocus();
    });
    expect(screen.queryByRole("form")).not.toBeInTheDocument();
  });

  it("Messaging_providers_open_in_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north], channels: channels("DealerOwned", "Managed"), connections: [active(1)] }).handlers);
    const routeTable = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 10, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(paths.admin.providers, undefined, { routes: routeTable });
    expect(await screen.findByRole("heading", { level: 1, name: "Messaging providers" })).toBeInTheDocument();
    expect(await screen.findByRole("heading", { level: 2, name: "Texting: your own Twilio account" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
