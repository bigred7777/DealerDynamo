import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, type HttpHandler } from "msw";
import { useState } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAccountServer, fakeMe } from "../../../test/fakeAccount";
import { fakeAdminServer, fakeSessionId, liveSession, recordSessionLosses, type AdminEntitlement, type FakeAdminOptions } from "../../../test/fixtures/admin";
import { settingRow } from "../../../test/fixtures/settings";
import { fakeRooftopId, fakeServerNow } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { LocationProbe } from "../../../test/LocationProbe";
import { renderWithProviders } from "../../../test/render";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";
import type { SessionEndReason } from "../area/sessionEnd";
import { AdminSettingsPage } from "./AdminSettingsPage";
import { viewAsClearLine, viewAsRecordedLine } from "./adminSettingWords";

const tenantId = fakeMe.tenantId;
const north = { rooftopId: fakeRooftopId(1), name: "Example Motors North" };
const south = { rooftopId: fakeRooftopId(2), name: "Example Motors South" };
const period = (key: string, value: string, rooftopId: string | null = null): AdminEntitlement => ({
  key,
  value,
  rooftopId,
  effectiveFrom: "2026-01-01T00:00:00Z",
  effectiveTo: null,
});
const contract = [period("sms.included", "true"), period("email.included", "true")];
const fixedNow = () => fakeServerNow;

type Options = Omit<FakeAdminOptions, "tenantId">;

interface Write {
  method: string;
  path: string;
  query: string;
  ifMatch: string | null;
  body: unknown;
}

const stopRecording: (() => void)[] = [];
afterEach(() => {
  for (const stop of stopRecording.splice(0)) stop();
});

/** Every write that reached the network, with its If-Match header and body (the fake records neither). */
function recordWrites(): Write[] {
  const writes: Write[] = [];
  const listener = ({ request }: { request: Request }) => {
    if (request.method === "GET") return;
    const url = new URL(request.url);
    const entry: Write = { method: request.method, path: url.pathname, query: url.search, ifMatch: request.headers.get("If-Match"), body: undefined };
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

interface Render {
  mode?: "dealer" | "viewAs";
  route?: string;
  before?: HttpHandler[];
  onSessionLost?: (reason: SessionEndReason) => void;
  harness?: boolean;
  onLocation?: (location: string) => void;
}

function renderPage(options: Options = {}, { mode = "dealer", route = "/", before = [], onSessionLost, harness = false, onLocation }: Render = {}) {
  const fake = fakeAdminServer({
    tenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    rooftops: [north, south],
    entitlements: contract,
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...options,
  });
  server.use(...fake.handlers);
  server.use(...before);
  const writes = recordWrites();
  const page = harness ? <Harness /> : <AdminSettingsPage now={fixedNow} />;
  // Inside a main region, as the shell renders area pages.
  const content = (
    <main>
      {onLocation !== undefined && <LocationProbe onLocation={onLocation} />}
      {page}
    </main>
  );
  const ui =
    mode === "dealer" ? (
      <DealerTestArea tenantId={tenantId}>{content}</DealerTestArea>
    ) : (
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)} {...(onSessionLost === undefined ? {} : { onSessionLost })}>
        {content}
      </ViewAsTestArea>
    );
  return { fake, writes, user: userEvent.setup(), ...renderWithProviders(ui, { route }) };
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
      {shown && <AdminSettingsPage now={fixedNow} />}
    </>
  );
}

const atStore = (store: { rooftopId: string }) => `/?store=${store.rooftopId}`;
const table = (name: string) => screen.getByRole("table", { name });
/** The row of `tableName` whose setting name (the first line of the row header) is `name`. */
function row(tableName: string, name: string): HTMLElement {
  const rows = within(table(tableName))
    .getAllByRole("row")
    .filter((r) => within(r).queryByRole("rowheader")?.firstElementChild?.textContent === name);
  expect(rows, `${tableName}: ${name}`).toHaveLength(1);
  return rows[0] as HTMLElement;
}
const cells = (r: HTMLElement) => within(r).getAllByRole("cell").map((c) => c.textContent);
const panel = () => screen.getByRole("region", { name: /^(Change|Stop using|Remove) / });
const toasts = async () => within(await screen.findByRole("region", { name: "Notifications" }));
const loaded = () => screen.findByRole("table", { name: "Sending hours" });
const puts = (writes: Write[]) => writes.filter((w) => w.method === "PUT");
/** The focusable wrapper of the panel's "changed since you opened it" banner. */
const staleBanner = () => {
  const title = within(panel()).getAllByText("Someone else changed this setting since you opened it.").find((e) => e.closest("[tabindex='-1']:not(h3)") !== null);
  return title?.closest("[tabindex='-1']:not(h3)") ?? null;
};

describe("AdminSettingsPage", () => {
  it("Dealer_tier_settings_can_be_changed_and_operator_tier_cannot", async () => {
    renderPage({ settings: [settingRow("QuietHoursStart", "09:00"), settingRow("TimeZone", "Eastern Standard Time")] });
    await loaded();
    expect(cells(row("Sending hours", "Sending starts")).slice(0, 2)).toEqual(["9:00 AM", "Your group's value"]);
    expect(cells(row("Sending hours", "Sending ends")).slice(0, 2)).toEqual(["9:00 PM", "The default"]);
    expect(within(row("Sending hours", "Sending starts")).getByRole("button", { name: "Change sending starts for your whole group" })).toBeInTheDocument();
    // Operator-tier settings: shown, read-only.
    for (const [area, name] of [
      ["Business details", "Time zone"],
      ["Campaigns", "Campaign audience"],
    ] as const) {
      const r = row(area, name);
      expect(within(r).queryByRole("button")).not.toBeInTheDocument();
      expect(r).toHaveTextContent("DealerDynamo sets this.");
    }
    expect(cells(row("Business details", "Time zone"))[0]).toBe("Eastern Time (New York, Toronto)");
    // The shell owns the h1; the page's headings start at h2.
    expect(screen.queryByRole("heading", { level: 1 })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "Sending hours" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Change_sends_no_reason_and_the_pinned_version", async () => {
    const own = settingRow("sms.senderName", "North", north.rooftopId);
    const { user, writes, fake } = renderPage({ settings: [own] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change texting sender name/ }));
    const box = panel();
    await waitFor(() => {
      expect(within(box).getByRole("heading", { name: `Change texting sender name for ${north.name}` })).toHaveFocus();
    });
    // No reason field for a dealer.
    expect(within(box).queryByLabelText(/Reason/)).not.toBeInTheDocument();
    const value = within(box).getByLabelText(/New value/);
    await user.clear(value);
    await user.type(value, "North Motors");
    expect(within(box).getByText(`Texting sender name for ${north.name} changes from North to North Motors.`)).toBeInTheDocument();
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["North Motors", "This store's own value"]);
    });
    expect(puts(writes)).toHaveLength(1);
    expect(puts(writes)[0]).toMatchObject({ path: "/api/settings/sms.senderName", ifMatch: `"${own.rowVersion}"` });
    // Exactly these members: no reason, nothing else.
    expect(puts(writes)[0]?.body).toStrictEqual({ rooftopId: north.rooftopId, value: "North Motors" });
    expect(fake.settingRows()[0]?.value).toBe("North Motors");
    expect((await toasts()).getByText(`Texting sender name for ${north.name} changed to North Motors.`)).toBeInTheDocument();
    // The panel closed and focus went back to its opener.
    await waitFor(() => {
      expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change texting sender name/ })).toHaveFocus();
    });
  });

  it("First_store_value_is_created_without_If_Match", async () => {
    const { user, writes } = renderPage({ settings: [settingRow("sms.senderName", "Example Group")] }, { route: atStore(north) });
    await loaded();
    expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["Example Group", "Your group's value"]);
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    const value = within(panel()).getByLabelText(/New value/);
    await user.clear(value);
    await user.type(value, "North");
    expect(
      within(panel()).getByText(`Texting sender name for ${north.name} changes from Example Group (the group value) to North, as the store's own value.`),
    ).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["North", "This store's own value"]);
    });
    expect(puts(writes)[0]).toMatchObject({ ifMatch: null, body: { rooftopId: north.rooftopId, value: "North" } });
  });

  it("Stale_change_keeps_the_input_and_offers_reload", async () => {
    const own = settingRow("sms.senderName", "North", north.rooftopId);
    const { user, writes, fake, queryClient } = renderPage({ settings: [own] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    const value = within(panel()).getByLabelText(/New value/);
    await user.clear(value);
    await user.type(value, "Mine");
    // Someone else changes it, and the page reads it again behind the open form.
    fake.changeSettingElsewhere("sms.senderName", north.rooftopId, "Theirs");
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(await within(panel()).findAllByText("Someone else changed this setting since you opened it.")).not.toHaveLength(0);
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(puts(writes)).toHaveLength(0);
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(within(panel()).queryAllByText("Someone else changed this setting since you opened it.")).toHaveLength(0);
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    expect(within(panel()).getByText(`Texting sender name for ${north.name} changes from Theirs to Mine.`)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(puts(writes)).toHaveLength(1);
    });
    const latest = fake.settingRows().find((r) => r.key === "sms.senderName");
    expect(latest?.value).toBe("Mine");
    expect(puts(writes)[0]?.ifMatch).not.toBe(`"${own.rowVersion}"`);
  });

  it("A_stale_refusal_keeps_the_input_and_reload_repins", async () => {
    const own = settingRow("sms.senderName", "North", north.rooftopId);
    const { user, writes, fake } = renderPage({ settings: [own] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.clear(within(panel()).getByLabelText(/New value/));
    await user.type(within(panel()).getByLabelText(/New value/), "Mine");
    // Changed elsewhere without the page reading it: the server refuses the pinned version (412).
    fake.changeSettingElsewhere("sms.senderName", north.rooftopId, "Theirs");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("Someone else changed this setting while you were working. Nothing was saved.")).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(await within(panel()).findByText("Reloaded. Check the value now shown, then save again.")).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.settingRows()[0]?.value).toBe("Mine");
    });
    expect(puts(writes)).toHaveLength(2);
  });

  it("Unchanged_value_is_not_sent", async () => {
    const { user, writes } = renderPage({ settings: [settingRow("sms.senderName", "North", north.rooftopId)] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("This is already the value. Nothing was sent.")).toBeInTheDocument();
    expect(writes).toHaveLength(0);
  });

  it("A_double_press_sends_one_request", async () => {
    const { user, writes, fake } = renderPage({ settings: [settingRow("sms.senderName", "North", north.rooftopId)] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.clear(within(panel()).getByLabelText(/New value/));
    await user.type(within(panel()).getByLabelText(/New value/), "Two");
    const held = fake.hold("PUT", "/api/settings/sms.senderName");
    const save = within(panel()).getByRole("button", { name: "Save change" });
    await user.click(save);
    await held.arrived;
    await user.click(save);
    await user.type(within(panel()).getByLabelText(/New value/), "{Enter}");
    held.release();
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name"))[0]).toBe("Two");
    });
    expect(puts(writes)).toHaveLength(1);
  });

  it("Store_value_is_cleared_back_with_a_confirmation", async () => {
    const own = settingRow("sms.senderName", "North", north.rooftopId);
    const { user, writes, fake } = renderPage({ settings: [settingRow("sms.senderName", "Example Group"), own] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Use the group's value again/ }));
    const box = panel();
    expect(await within(box).findByText(`${north.name}'s own value (North) is removed. The store then follows the group value: Example Group.`)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(box).getByRole("button", { name: "Use the group's value" }));
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["Example Group", "Your group's value"]);
    });
    expect(writes).toEqual([expect.objectContaining({ method: "DELETE", path: "/api/settings/sms.senderName", query: `?rooftopId=${north.rooftopId}`, ifMatch: `"${own.rowVersion}"` })]);
    expect(fake.settingRows()).toHaveLength(1);
    expect((await toasts()).getByText(`${north.name} now uses your group's value for texting sender name.`)).toBeInTheDocument();
    // The clear button went with the store's own value: focus is on the row's Change button.
    await waitFor(() => {
      expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ })).toHaveFocus();
    });
  });

  it("A_stale_clear_reloads_once_and_names_the_new_value", async () => {
    const own = settingRow("sms.senderName", "North", north.rooftopId);
    const { user, writes, fake } = renderPage({ settings: [settingRow("sms.senderName", "Example Group"), own] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Use the group's value again/ }));
    expect(await within(panel()).findByText(`${north.name}'s own value (North) is removed. The store then follows the group value: Example Group.`)).toBeInTheDocument();
    // Changed elsewhere without the page reading it: the server refuses the pinned version (412).
    fake.changeSettingElsewhere("sms.senderName", north.rooftopId, "Theirs");
    await user.click(within(panel()).getByRole("button", { name: "Use the group's value" }));
    expect(await within(panel()).findByText("Someone else changed this setting while you were working. Nothing was saved.")).toBeInTheDocument();
    // Nothing is typed in this panel, so nothing says it is kept.
    expect(within(panel()).getByText("Reload to see the latest value, then try again.")).toBeInTheDocument();
    expect(within(panel()).queryByText(/What you typed/)).not.toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Reload" }));
    expect(await within(panel()).findByText("Reloaded. Check the values now shown, then try again.")).toBeInTheDocument();
    // One Reload re-pins: the sentence names the value now stored, and no second Reload is asked for.
    expect(within(panel()).getByText(`${north.name}'s own value (Theirs) is removed. The store then follows the group value: Example Group.`)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Reload" })).not.toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Use the group's value" }));
    await waitFor(() => {
      expect(fake.settingRows()).toHaveLength(1);
    });
    const deletes = writes.filter((w) => w.method === "DELETE");
    expect(deletes).toHaveLength(2);
    expect(deletes[1]?.ifMatch).not.toBe(deletes[0]?.ifMatch);
  });

  it("A_store_only_setting_is_cleared_back_to_the_default", async () => {
    renderPage({ settings: [settingRow("email.senderDisplayName", "North Sales", north.rooftopId)] }, { route: atStore(north) });
    const user = userEvent.setup();
    await loaded();
    await user.click(within(row("Email", "Email sender name")).getByRole("button", { name: /^Use the default again/ }));
    expect(await within(panel()).findByText(`${north.name}'s own value (North Sales) is removed. The store then follows the default: Not set.`)).toBeInTheDocument();
  });

  it("Clearing_a_switch_outside_the_contract_says_it_stays_off", async () => {
    renderPage(
      { settings: [settingRow("sms.enabled", "false", north.rooftopId)], entitlements: [period("sms.included", "true"), period("sms.included", "false", north.rooftopId), period("email.included", "true")] },
      { route: atStore(north) },
    );
    const user = userEvent.setup();
    await loaded();
    // The store's own "off" is its own value, not the contract's.
    expect(cells(row("Texting", "Texting")).slice(0, 2)).toEqual(["Off", "This store's own value"]);
    await user.click(within(row("Texting", "Texting")).getByRole("button", { name: /^Use the default again/ }));
    expect(
      await within(panel()).findByText(`${north.name}'s own value (Off) is removed. Texting stays off at ${north.name}, because your contract does not include texting there.`),
    ).toBeInTheDocument();
  });

  it("Clear_is_absent_in_view_as_mode", async () => {
    const { writes } = renderPage({ settings: [settingRow("sms.senderName", "Example Group"), settingRow("sms.senderName", "North", north.rooftopId)] }, { mode: "viewAs", route: atStore(north) });
    await loaded();
    expect(screen.queryByRole("button", { name: /Use the (group's value|default) again/ })).not.toBeInTheDocument();
    expect(screen.getByText(viewAsClearLine)).toBeInTheDocument();
    expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ })).toBeInTheDocument();
    expect(writes).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("The_view_as_clear_line_is_shown_at_store_level_only", async () => {
    renderPage({}, { mode: "viewAs" });
    await loaded();
    expect(screen.queryByText(viewAsClearLine)).not.toBeInTheDocument();
  });

  it("View_as_change_sends_both_headers_and_says_how_it_is_recorded", async () => {
    const { user, fake } = renderPage({}, { mode: "viewAs", route: atStore(north) });
    await loaded();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    expect(within(panel()).getByText(viewAsRecordedLine)).toBeInTheDocument();
    const value = within(panel()).getByLabelText(/New value/);
    await user.clear(value);
    await user.type(value, "20");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.settingRows()).toEqual([expect.objectContaining({ key: "LeadResponseSlaMinutes", rooftopId: north.rooftopId, value: "20" })]);
    });
    const sent = fake.requests.filter((r) => r.method === "PUT");
    expect(sent).toEqual([expect.objectContaining({ path: "/api/settings/LeadResponseSlaMinutes", tenantHeader: tenantId, sessionHeader: fakeSessionId(1) })]);
  });

  it("Contract_limited_setting_says_so_and_cannot_be_turned_on", async () => {
    const { user, writes } = renderPage(
      {
        // South holds its own "off" while texting is not in its contract: the server sends it as the store's own value, never clamped.
        settings: [settingRow("sms.enabled", "false", south.rooftopId)],
        entitlements: [period("sms.included", "true"), period("sms.included", "false", north.rooftopId), period("sms.included", "false", south.rooftopId), period("email.included", "true")],
      },
      { route: atStore(north) },
    );
    await loaded();
    const texting = await waitFor(() => {
      const r = row("Texting", "Texting");
      expect(r).toHaveTextContent("Your contract does not include texting at this store. DealerDynamo can add it.");
      return r;
    });
    expect(cells(texting).slice(0, 2)).toEqual(["Off", "Limited by your contract"]);
    expect(within(texting).queryByRole("button")).not.toBeInTheDocument();
    expect(within(texting).getByRole("link", { name: "See your contract and limits" })).toHaveAttribute("href", "/admin/limits");
    // The dealer-voice description, not the staff one.
    expect(texting).toHaveTextContent("Your own switch for texting at the store.");
    // Email is in the contract: it can be changed.
    expect(within(row("Email", "Email")).getByRole("button", { name: /^Change/ })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // The probe: the store's own "off" is not offered Change either, so it cannot be "turned on" behind the contract.
    await user.selectOptions(screen.getByLabelText("Show settings for"), south.rooftopId);
    const southTexting = await waitFor(() => {
      const r = row("Texting", "Texting");
      expect(cells(r).slice(0, 2)).toEqual(["Off", "This store's own value"]);
      expect(r).toHaveTextContent("Your contract does not include texting at this store. DealerDynamo can add it.");
      return r;
    });
    expect(within(southTexting).queryByRole("button", { name: /^Change/ })).not.toBeInTheDocument();
    expect(within(southTexting).getByRole("link", { name: "See your contract and limits" })).toBeInTheDocument();
    // The store's own value can still be given up (the confirmation says it stays off).
    expect(within(southTexting).getByRole("button", { name: /^Use the default again/ })).toBeInTheDocument();
    expect(writes).toHaveLength(0);
  });

  it("A_hidden_own_value_behind_the_contract_can_be_removed", async () => {
    // The store holds its own "true" while texting is not in its contract: the server shows it clamped, with the store row's version.
    const own = settingRow("sms.enabled", "true", north.rooftopId);
    const { user, writes, fake } = renderPage(
      { settings: [own], entitlements: [period("sms.included", "false"), period("email.included", "true")] },
      { route: atStore(north) },
    );
    await loaded();
    const texting = row("Texting", "Texting");
    expect(cells(texting).slice(0, 2)).toEqual(["Off", "Limited by your contract"]);
    await user.click(await within(texting).findByRole("button", { name: /^Remove this store's own setting/ }));
    expect(
      await within(panel()).findByText(`${north.name}'s own setting for texting is removed. Texting stays off at ${north.name}, because your contract does not include texting there.`),
    ).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Remove this store's own setting" }));
    await waitFor(() => {
      expect(fake.settingRows()).toHaveLength(0);
    });
    expect(writes).toEqual([expect.objectContaining({ method: "DELETE", ifMatch: `"${own.rowVersion}"` })]);
    expect((await toasts()).getByText(`${north.name} no longer has its own setting for texting.`)).toBeInTheDocument();
  });

  it("A_switch_cannot_be_changed_while_the_contract_is_being_checked", async () => {
    const { fake } = renderPage({ settings: [settingRow("sms.enabled", "false", north.rooftopId)] }, { route: atStore(north) });
    const held = fake.hold("GET", "/api/admin/entitlements");
    await loaded();
    await held.arrived;
    const texting = row("Texting", "Texting");
    expect(texting).toHaveTextContent("Checking your contract.");
    expect(within(texting).queryByRole("button")).not.toBeInTheDocument();
    // Other settings do not wait for the contract.
    expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ })).toBeInTheDocument();
    held.release();
    expect(await within(row("Texting", "Texting")).findByRole("button", { name: /^Change/ })).toBeInTheDocument();
  });

  it("A_switch_cannot_be_changed_when_the_contract_could_not_be_checked", async () => {
    let fail = true;
    const { user } = renderPage(
      { settings: [settingRow("sms.enabled", "false", north.rooftopId)] },
      {
        route: atStore(north),
        before: [http.get("/api/admin/entitlements", () => (fail ? problemResponse(503, "service-unavailable", "Unavailable") : undefined))],
      },
    );
    await loaded();
    expect(await screen.findAllByText("We could not check your contract, so texting and email cannot be changed here right now.")).not.toHaveLength(0);
    const texting = row("Texting", "Texting");
    expect(texting).toHaveTextContent("We could not check your contract just now.");
    expect(within(texting).queryByRole("button")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await within(row("Texting", "Texting")).findByRole("button", { name: /^Change/ })).toBeInTheDocument();
    expect(screen.queryAllByText("We could not check your contract, so texting and email cannot be changed here right now.")).toHaveLength(0);
  });

  it("The_contract_link_stays_inside_the_view", async () => {
    renderPage({ entitlements: [] }, { mode: "viewAs", route: atStore(north) });
    await loaded();
    expect(within(row("Texting", "Texting")).getByRole("link", { name: "See your contract and limits" })).toHaveAttribute("href", `/view-as/${tenantId}/limits`);
  });

  it("Quiet_hours_pair_rule_is_explained", async () => {
    const { user } = renderPage(
      { settings: [settingRow("QuietHoursStart", "11:00"), settingRow("QuietHoursStart", "09:00", north.rooftopId), settingRow("QuietHoursEnd", "12:00", north.rooftopId), settingRow("TimeZone", "Eastern Standard Time")] },
      { route: atStore(north) },
    );
    await loaded();
    await user.click(within(row("Sending hours", "Sending starts")).getByRole("button", { name: /^Change/ }));
    expect(within(panel()).getByText(/Sending now ends at 12:00 PM at Example Motors North, so the start must be before that\./)).toBeInTheDocument();
    expect(within(panel()).getByText(/In the store's time zone: Eastern Time \(New York, Toronto\)\./)).toBeInTheDocument();
    const time = within(panel()).getByLabelText(/New value/);
    await user.clear(time);
    await user.type(time, "12:30");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("The start must be before the end time in use here (12:00 PM). Change the end first.")).toBeInTheDocument();
    expect(time).toHaveFocus();
  });

  it("A_clear_refused_by_the_pair_rule_is_explained", async () => {
    const ownStart = settingRow("QuietHoursStart", "09:00", north.rooftopId);
    const { user, writes } = renderPage(
      { settings: [settingRow("QuietHoursStart", "11:00"), ownStart, settingRow("QuietHoursEnd", "10:00", north.rooftopId)] },
      { route: atStore(north) },
    );
    await loaded();
    await user.click(within(row("Sending hours", "Sending starts")).getByRole("button", { name: /^Use the group's value again/ }));
    await within(panel()).findByText(/is removed/);
    await user.click(within(panel()).getByRole("button", { name: "Use the group's value" }));
    expect(await within(panel()).findByText("The group's start time would not come before this store's end time (10:00 AM). Change the store's end first.")).toBeInTheDocument();
    expect(writes).toHaveLength(1);
  });

  it("Group_change_sentence_says_stores_with_their_own_value_keep_it", async () => {
    const { user } = renderPage();
    await loaded();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const value = within(panel()).getByLabelText(/New value/);
    await user.clear(value);
    await user.type(value, "30");
    expect(
      within(panel()).getByText("Lead response target for your whole group changes from 15 minutes (the default) to 30 minutes. Stores with their own value keep it."),
    ).toBeInTheDocument();
  });

  it("A_first_save_rechecks_and_sends_nothing_when_a_value_has_appeared", async () => {
    const { user, writes, fake } = renderPage({}, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.type(within(panel()).getByLabelText(/New value/), "Mine");
    // Someone else gives the store its own value; the page has not read it yet.
    fake.changeSettingElsewhere("sms.senderName", north.rooftopId, "Theirs");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findAllByText("Someone else changed this setting since you opened it.")).not.toHaveLength(0);
    expect(writes).toHaveLength(0);
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    // The person pressed Save: the banner that explains why nothing was sent takes focus.
    await waitFor(() => {
      expect(staleBanner()).toHaveFocus();
    });
  });

  it("A_failed_recheck_sends_nothing_and_says_so", async () => {
    const { user, writes } = renderPage({}, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.type(within(panel()).getByLabelText(/New value/), "Mine");
    server.use(http.get("/api/settings", () => problemResponse(503, "service-unavailable", "Unavailable")));
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("We could not check the latest value, so nothing was sent.")).toBeInTheDocument();
    expect(writes).toHaveLength(0);
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
  });

  it("A_racing_first_save_is_handled_as_stale", async () => {
    const { user, writes, fake } = renderPage({}, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.type(within(panel()).getByLabelText(/New value/), "Mine");
    const held = fake.hold("PUT", "/api/settings/sms.senderName");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await held.arrived;
    // Created by someone else after the re-check and before the write is handled: the server answers 428.
    fake.changeSettingElsewhere("sms.senderName", north.rooftopId, "Theirs");
    held.release();
    expect(await within(panel()).findByText("Someone else changed this setting while you were working. Nothing was saved.")).toBeInTheDocument();
    expect(within(panel()).getByRole("button", { name: "Reload" })).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    expect(puts(writes)).toEqual([expect.objectContaining({ ifMatch: null })]);
  });

  it("Refusals_at_your_level_and_for_the_whole_group_are_explained", async () => {
    // A group-wide value with crm.configure at one store only: the server's 403.
    const { user, writes } = renderPage({ crmConfigure: "firstStore" });
    await loaded();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const value = within(panel()).getByLabelText(/New value/);
    await user.clear(value);
    await user.type(value, "30");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(
      await within(panel()).findByText(
        "Changing this for your whole group needs the right to change settings at every store. You can change it for a single store, or ask the person who manages your DealerDynamo account.",
      ),
    ).toBeInTheDocument();
    expect(value).toHaveValue("30");
    const reads = writes.length;
    // A tier refused by the server (the page did not know): plain words, nothing else changes.
    server.use(http.put("/api/settings/:key", () => problemResponse(403, "forbidden", "This setting cannot be changed at your level.")));
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("DealerDynamo sets this setting, so it cannot be changed here.")).toBeInTheDocument();
    expect(value).toHaveValue("30");
    expect(writes.length).toBe(reads + 1);
  });

  it("Settings_read_refusal_is_explained", async () => {
    renderPage({ crmConfigure: false });
    expect(await screen.findByRole("heading", { name: "You cannot view or change messaging settings" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Store_the_dealer_cannot_configure_is_explained", async () => {
    renderPage({ crmConfigure: "firstStore" }, { route: atStore(south) });
    expect(await screen.findByRole("heading", { name: `You cannot change settings for ${south.name}` })).toBeInTheDocument();
    // The selector stays, so another store can be chosen.
    expect(screen.getByLabelText("Show settings for")).toHaveValue(south.rooftopId);
  });

  it("Session_lost_mid_edit_holds_save_back", async () => {
    const losses = recordSessionLosses();
    const locations: string[] = [];
    const { user, writes, fake } = renderPage({}, { mode: "viewAs", route: atStore(north), onSessionLost: losses.onSessionLost, onLocation: (l) => locations.push(l) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.type(within(panel()).getByLabelText(/New value/), "Mine");
    fake.endSession(fakeSessionId(1));
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("Viewing as the dealer has ended. Nothing was saved.")).toBeInTheDocument();
    expect(losses.reasons).toEqual(["impersonation-ended"]);
    // The re-check read was refused (the PUT was never sent), and pressing Save again sends nothing.
    const sent = writes.length;
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(writes.length).toBe(sent);
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Mine");
    expect(puts(writes)).toHaveLength(0);
    // The page never navigates for it (Task 10's provider leaves the view).
    expect(new Set(locations)).toEqual(new Set([atStore(north)]));
  });

  it("Session_lost_on_the_write_holds_save_back", async () => {
    const losses = recordSessionLosses();
    const locations: string[] = [];
    const { user, writes, fake } = renderPage({ settings: [settingRow("sms.senderName", "North", north.rooftopId)] }, { mode: "viewAs", route: atStore(north), onSessionLost: losses.onSessionLost, onLocation: (l) => locations.push(l) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.clear(within(panel()).getByLabelText(/New value/));
    await user.type(within(panel()).getByLabelText(/New value/), "Mine");
    fake.endSession(fakeSessionId(1));
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("Viewing as the dealer has ended. Nothing was saved.")).toBeInTheDocument();
    expect(losses.reasons).toEqual(["impersonation-ended"]);
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(puts(writes)).toHaveLength(1);
    // The page never navigates for it (Task 10's provider leaves the view).
    expect(new Set(locations)).toEqual(new Set([atStore(north)]));
  });

  it("Reminder_template_is_read_only_for_the_dealer", async () => {
    renderPage();
    await loaded();
    const r = row("Leads and appointments", "Appointment reminder message");
    expect(within(r).queryByRole("button")).not.toBeInTheDocument();
    expect(r).toHaveTextContent("You will choose this with your message templates.");
    expect(cells(r)[0]).toBe("Not chosen");
  });

  it("Store_only_settings_at_group_level_say_to_choose_a_store", async () => {
    renderPage();
    await loaded();
    const r = row("Email", "Email sender name");
    expect(cells(r).slice(0, 2)).toEqual(["Set for each store", ""]);
    expect(r).toHaveTextContent("Choose a store above to see or change it.");
    expect(within(r).queryByRole("button")).not.toBeInTheDocument();
  });

  it("Unknown_store_shows_the_whole_group_and_says_why", async () => {
    const locations: string[] = [];
    renderPage({}, { route: "/?store=00000000-0000-4000-8000-00000000ffff", onLocation: (l) => locations.push(l) });
    await loaded();
    expect(screen.getByText("That store is not one of your stores, so your whole group is shown.")).toBeInTheDocument();
    expect(screen.getByLabelText("Show settings for")).toHaveValue("");
    await waitFor(() => {
      expect(locations.at(-1)).toBe("/");
    });
  });

  it("Switching_store_closes_the_open_panel_and_keeps_it_in_the_address", async () => {
    const locations: string[] = [];
    const { user } = renderPage({}, { onLocation: (l) => locations.push(l) });
    await loaded();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    expect(panel()).toBeInTheDocument();
    await user.selectOptions(screen.getByLabelText("Show settings for"), north.rooftopId);
    await waitFor(() => {
      expect(locations.at(-1)).toBe(`/?store=${north.rooftopId}`);
    });
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    await screen.findByRole("table", { name: "Texting" });
    expect(cells(row("Email", "Email sender name"))[1]).toBe("The default");
  });

  it("Background_reread_never_closes_a_typed_form", async () => {
    const { user, fake, queryClient, writes } = renderPage({}, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting")).getByRole("button", { name: /^Change/ }));
    await user.selectOptions(within(panel()).getByLabelText(/New value/), "false");
    // The contract changes behind the open form: texting is no longer included at this store.
    fake.setEntitlements([period("sms.included", "false"), period("email.included", "true")]);
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(await within(panel()).findAllByText("This setting can no longer be changed here.")).not.toHaveLength(0);
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("false");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(puts(writes)).toHaveLength(0);
    await user.click(within(panel()).getByRole("button", { name: "Close" }));
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
  });

  it("A_background_reread_while_saving_keeps_the_panel", async () => {
    const { user, fake, queryClient } = renderPage({ settings: [settingRow("sms.senderName", "North", north.rooftopId)] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.clear(within(panel()).getByLabelText(/New value/));
    await user.type(within(panel()).getByLabelText(/New value/), "Busy");
    const held = fake.hold("PUT", "/api/settings/sms.senderName");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await held.arrived;
    // A read in the background while the write is on its way: the panel and what was typed stay, still saving.
    await queryClient.invalidateQueries({ queryKey: ["admin"] });
    expect(panel()).toBeInTheDocument();
    expect(within(panel()).getByLabelText(/New value/)).toHaveValue("Busy");
    expect(within(panel()).getByRole("button", { name: "Save change" })).toHaveAttribute("aria-disabled", "true");
    held.release();
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name"))[0]).toBe("Busy");
    });
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
  });

  it("A_clear_with_no_group_value_says_the_default", async () => {
    const { user } = renderPage({ settings: [settingRow("sms.senderName", "North", north.rooftopId)] }, { route: atStore(north) });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Use the group's value again/ }));
    expect(await within(panel()).findByText(`${north.name}'s own value (North) is removed. The store then follows the default: Not set.`)).toBeInTheDocument();
    expect(within(panel()).getByRole("heading", { name: `Stop using ${north.name}'s own value for texting sender name` })).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Use the default" }));
    expect((await toasts()).getByText(`${north.name} now uses the default for texting sender name.`)).toBeInTheDocument();
  });

  it("A_panel_that_goes_away_while_saving_leaves_the_page_usable", async () => {
    const { user, fake } = renderPage({ settings: [settingRow("sms.senderName", "North", north.rooftopId)] }, { route: atStore(north), harness: true });
    await loaded();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    await user.clear(within(panel()).getByLabelText(/New value/));
    await user.type(within(panel()).getByLabelText(/New value/), "Gone");
    const held = fake.hold("PUT", "/api/settings/sms.senderName");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    await held.arrived;
    await user.click(screen.getByRole("button", { name: "Leave the page" }));
    held.release();
    await user.click(screen.getByRole("button", { name: "Open the page" }));
    await loaded();
    // Nothing is busy on the page that opened again: Change works.
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    expect(panel()).toBeInTheDocument();
  });

  it("Messaging_settings_open_in_the_area", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(...fakeAdminServer({ tenantId, caller: "dealerAdmin", rooftops: [north], entitlements: contract }).handlers);
    const routeTable = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 10, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    renderApp(`${paths.admin.settings}?store=${north.rooftopId}`, undefined, { routes: routeTable });
    expect(await screen.findByRole("heading", { level: 1, name: "Messaging settings" })).toBeInTheDocument();
    await loaded();
    expect(screen.getByLabelText("Show settings for")).toHaveValue(north.rooftopId);
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
