import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http } from "msw";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { fakeAccountServer } from "../../test/fakeAccount";
import { entitlement, fakeEntitlementId, fakeLimits } from "../../test/fixtures/limits";
import { BackButton } from "../../test/BackButton";
import { approvedSource, fakeSettings, leadSource, settingRow, type FakeSettingsOptions } from "../../test/fixtures/settings";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { useNavigate } from "react-router";
import { DealerLayout } from "../dealers/DealerLayout";
import { dealerKey } from "../dealers/useDealer";
import { leadSourcesKey, settingsKey } from "./useSettings";

/** Test helper: the browser's Forward button. */
function ForwardButton() {
  const navigate = useNavigate();
  return (
    <button type="button" onClick={() => void navigate(1)}>
      Test forward
    </button>
  );
}

const tenantId = fakeTenantId(31);
const north = fakeRooftopId(1); // "Example North Store", Eastern
const south = fakeRooftopId(2); // "Example South Store", Eastern

const sources = {
  web: leadSource(1, "Example Web Leads", { provider: "Example Vendor" }),
  referrals: leadSource(2, "Example Referrals", { category: "Referral" }),
  show: leadSource(3, "Example Auto Show", { category: "Event" }),
};

const consentOn = [entitlement({ id: fakeEntitlementId(60), key: "sms.allowThirdPartyLeadConsent", value: "true" })];

function dealer(overrides: Partial<TenantDetail> = {}): TenantDetail {
  return tenantDetail({ id: tenantId, name: "Maple Fictional Motors", ...overrides });
}

function baseRows() {
  return [
    settingRow("TimeZone", "Eastern Standard Time"),
    settingRow("QuietHoursStart", "09:00"),
    settingRow("sms.senderName", "Maple Motors"),
    settingRow("sms.senderName", "Maple North", north),
    settingRow("LeadResponseSlaMinutes", "30"),
  ];
}

async function open(options: FakeSettingsOptions = {}, { tenant = dealer(), path = paths.dealerSettings(tenantId), back = false } = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  const dealerFake = fakeDealer(tenant);
  server.use(...dealerFake.handlers);
  const fake = fakeSettings(tenantId, {
    rows: baseRows(),
    leadSources: Object.values(sources),
    approved: [approvedSource(1, sources.web)],
    entitlements: consentOn,
    ...options,
  });
  server.use(...fake.handlers);
  const app = renderApp(
    path,
    back ? (
      <>
        <BackButton />
        <ForwardButton />
      </>
    ) : undefined,
    {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    },
  );
  await screen.findByRole("table", { name: "Sending hours" });
  return { app, fake, dealerFake, user: userEvent.setup() };
}

const table = (name: string) => screen.getByRole("table", { name });
/** The row of `table` whose setting name (the first line of the row header) is `name`. */
function row(tableName: string, name: string): HTMLElement {
  const rows = within(table(tableName))
    .getAllByRole("row")
    .filter((r) => within(r).queryByRole("rowheader")?.firstElementChild?.textContent === name);
  expect(rows, `${tableName}: ${name}`).toHaveLength(1);
  return rows[0] as HTMLElement;
}
const cells = (r: HTMLElement) => within(r).getAllByRole("cell").map((c) => c.textContent);
const panel = () => screen.getByRole("region", { name: /^(Change|Clear) / });
const toasts = async () => within(await screen.findByRole("region", { name: "Notifications" }));

describe("SettingsPage", () => {
  it("Shows_settings_with_source_and_tier", async () => {
    await open({ clamped: ["email.enabled"] });

    // Group level: values, where they come from, who may change them.
    expect(cells(row("Sending hours", "Sending starts")).slice(0, 3)).toEqual(["9:00 AM", "Group", "Dealer can change this"]);
    expect(cells(row("Sending hours", "Sending ends")).slice(0, 3)).toEqual(["9:00 PM", "Default", "Dealer can change this"]);
    expect(cells(row("Campaigns", "Campaign audience")).slice(0, 3)).toEqual(["Customers of the scheduler's own stores", "Default", "Staff only"]);
    expect(cells(row("Business details", "Time zone")).slice(0, 3)).toEqual(["Eastern Time (New York, Toronto)", "Group", "Staff only"]);
    expect(cells(row("Leads and appointments", "Lead response target"))[0]).toBe("30 minutes");
    expect(within(row("Sending hours", "Sending starts")).getByRole("button", { name: "Change sending starts for the whole group" })).toBeInTheDocument();
    // A store-only setting at the group level: information, no Change.
    const rate = row("Campaigns", "Campaign texting speed");
    expect(within(rate).getByText("Set for each store: choose a store above.")).toBeInTheDocument();
    expect(within(rate).queryByRole("button")).not.toBeInTheDocument();
    // The reminder message is chosen by the dealer.
    expect(within(row("Leads and appointments", "Appointment reminder message")).getByText("Chosen in the dealer's own area.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Store_view_shows_the_store_value_inherited_values_and_the_clamp", async () => {
    const { app } = await open({ clamped: ["email.enabled"] }, { path: paths.dealerSettings(tenantId, north) });
    expect(screen.getByRole("combobox", { name: /Show settings for/ })).toHaveValue(north);
    expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["Maple North", "Example North Store"]);
    expect(cells(row("Sending hours", "Sending starts")).slice(0, 2)).toEqual(["9:00 AM", "Group"]);
    // Group-only at a store: information.
    expect(within(row("Campaigns", "Campaign audience")).getByText("Set for the whole group.")).toBeInTheDocument();
    // Off because email is not in the contract: no Change, a link to the contract limits.
    const email = row("Email", "Email");
    expect(cells(email).slice(0, 2)).toEqual(["Off", "Off because it is not in the contract"]);
    expect(within(email).queryByRole("button")).not.toBeInTheDocument();
    expect(within(email).getByRole("link", { name: "See Contract limits" })).toHaveAttribute("href", paths.dealerLimits(tenantId));
    expect(await axe(document.body)).toHaveNoViolations();

    // Back to the whole group: the store leaves the address.
    await userEvent.setup().selectOptions(screen.getByRole("combobox", { name: /Show settings for/ }), "");
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerSettings(tenantId));
    });
  });

  it("Ignores_a_store_that_is_not_this_dealers", async () => {
    const { fake } = await open({}, { path: paths.dealerSettings(tenantId, fakeRooftopId(99)) });
    expect(screen.getByRole("combobox", { name: /Show settings for/ })).toHaveValue("");
    expect(fake.listRequests.every((level) => level === "group")).toBe(true);
  });

  it("Store_override_and_clear_back_to_group", async () => {
    const { app, fake, user } = await open({}, { back: true });
    // Choosing a store is a history push and keeps it in the address: Back returns to the whole group.
    await user.selectOptions(screen.getByRole("combobox", { name: /Show settings for/ }), north);
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerSettings(tenantId, north));
    });
    await screen.findByText("Maple North");
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerSettings(tenantId));
    });
    expect(screen.getByRole("combobox", { name: /Show settings for/ })).toHaveValue("");
    await user.selectOptions(screen.getByRole("combobox", { name: /Show settings for/ }), north);
    await screen.findByText("Maple North");

    // Overriding an inherited value: a PUT for the store, with no If-Match (the store has no value of its own yet).
    await user.click(within(row("Sending hours", "Sending starts")).getByRole("button", { name: /^Change/ }));
    const change = panel();
    expect(within(change).getByText(/In the store's time zone: Eastern Time \(New York, Toronto\)\./)).toBeInTheDocument();
    const time = within(change).getByLabelText(/New value/);
    await user.clear(time);
    await user.type(time, "10:30");
    await user.type(within(change).getByRole("textbox", { name: /Reason/ }), "Store opens later");
    expect(
      within(change).getByText(
        "Sending starts for Example North Store changes from 9:00 AM (the group value) to 10:30 AM (Eastern Time), as the store's own value.",
      ),
    ).toBeInTheDocument();
    await user.click(within(change).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(cells(row("Sending hours", "Sending starts")).slice(0, 2)).toEqual(["10:30 AM", "Example North Store"]);
    });
    expect(fake.writes[0]).toEqual({ method: "PUT", key: "QuietHoursStart", rooftopId: north, ifMatch: null, value: "10:30", reason: "Store opens later" });
    expect((await toasts()).getByText("Sending starts for Example North Store changed to 10:30 AM.")).toBeInTheDocument();

    // Clearing the store's own sender name: the panel says what the store will follow; a reason is required.
    const ownVersion = fake.rows().find((r) => r.key === "sms.senderName" && r.rooftopId === north)?.rowVersion ?? "";
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Clear back to the group value/ }));
    const clear = panel();
    expect(within(clear).getByText("Example North Store's own value (Maple North) is removed. The store then follows the group value: Maple Motors.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(clear).getByRole("button", { name: "Clear back to the group value" }));
    expect(await within(clear).findByText("Enter a reason, up to 500 characters.")).toBeInTheDocument();
    expect(fake.writes).toHaveLength(1);
    await user.type(within(clear).getByRole("textbox", { name: /Reason/ }), "  Use the group name  ");
    await user.click(within(clear).getByRole("button", { name: "Clear back to the group value" }));
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["Maple Motors", "Group"]);
    });
    expect(fake.writes[1]).toEqual({ method: "DELETE", key: "sms.senderName", rooftopId: north, ifMatch: `"${ownVersion}"`, reason: "Use the group name" });
    expect((await toasts()).getByText("Example North Store no longer has its own texting sender name.")).toBeInTheDocument();
    // The Clear button went with the store's value: focus is on the row's Change button.
    await waitFor(() => {
      expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ })).toHaveFocus();
    });
    expect(within(row("Texting", "Texting sender name")).queryByRole("button", { name: /^Clear/ })).not.toBeInTheDocument();
  });

  it("Clearing_a_value_someone_else_already_cleared_says_so", async () => {
    const { fake, user } = await open({}, { path: paths.dealerSettings(tenantId, north) });
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Clear back to the group value/ }));
    fake.remove("sms.senderName", north);
    await user.type(within(panel()).getByRole("textbox", { name: /Reason/ }), "Tidy up");
    await user.click(within(panel()).getByRole("button", { name: "Clear back to the group value" }));
    expect(await screen.findByTestId("settings-announcer")).toHaveTextContent("This store's own value was already removed, so the store follows the group value.");
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["Maple Motors", "Group"]);
    });
    expect(screen.queryByRole("region", { name: /^Clear / })).not.toBeInTheDocument();
  });

  it("Every_change_needs_a_reason", async () => {
    const { fake, user } = await open();
    // A Dealer-tier setting still needs a reason when staff change it.
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "Maple Fictional Motors");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    const reason = within(box).getByRole("textbox", { name: /Reason/ });
    await waitFor(() => {
      expect(reason).toHaveFocus();
    });
    expect(within(box).getByText("Enter a reason, up to 500 characters.")).toBeInTheDocument();
    expect(fake.writes).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();

    await user.type(reason, "Dealer asked by phone");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    // The group already has a value: the PUT sends its version as If-Match (quoted).
    expect(fake.writes[0]).toMatchObject({ method: "PUT", key: "sms.senderName", rooftopId: null, value: "Maple Fictional Motors", reason: "Dealer asked by phone" });
    expect(fake.writes[0]?.ifMatch).toMatch(/^"[A-Za-z0-9+/=]+"$/);
    // Saved: the panel closes and focus goes back to its Change button.
    await waitFor(() => {
      expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ })).toHaveFocus();
    });
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
  });

  it("Number_setting_enforces_its_limits_before_sending", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    expect(value).toHaveAccessibleDescription(/A whole number from 1 to 10,080 \(minutes\)\./);
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Faster target");
    for (const typed of ["0", "10081", "1.5", "ten"]) {
      await user.clear(value);
      await user.type(value, typed);
      await user.click(within(box).getByRole("button", { name: "Save change" }));
      expect(await within(box).findByText(/^Enter a whole number from 1 to 10,080/)).toBeInTheDocument();
    }
    expect(fake.writes).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
    await user.clear(value);
    await user.type(value, "10080");
    expect(within(box).getByText("Lead response target for the whole group changes from 30 minutes to 10,080 minutes. Stores with their own value keep it.")).toBeInTheDocument();
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(fake.writes[0]?.value).toBe("10080");
  });

  it("Time_of_day_is_checked_against_the_sending_window", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Sending hours", "Sending ends")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    expect(within(box).getByText(/Each store applies it in its own time zone\. The group's time zone is Eastern Time \(New York, Toronto\)\./)).toBeInTheDocument();
    const time = within(box).getByLabelText(/New value/);
    await user.clear(time);
    await user.type(time, "21:30");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Later evenings");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("Choose a time after 8:00 AM and no later than 9:00 PM.")).toBeInTheDocument();
    expect(fake.writes).toHaveLength(0);

    // The server's cross-check (start before end) is said in plain words, never with its raw key names.
    fake.answerWritesWith(() =>
      problemResponse(400, "validation-failed", "The request is not valid.", {
        errors: { value: ["The end must be after the effective QuietHoursStart (09:00); change the start first."] },
      }),
    );
    await user.clear(time);
    await user.type(time, "08:30");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("The end must be after the start time in use here (9:00 AM). Change the start first.")).toBeInTheDocument();
    expect(screen.queryByText(/QuietHoursStart/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("System_settings_are_read_only", async () => {
    await open({
      systemKeys: ["sms.senderName"],
      extraViews: [
        { key: "sms.futureThing", value: "7", source: "tenant", editable: true, type: "Int", scope: "Both", editableBy: "Dealer", enumValues: null, rowVersion: null },
        { key: "email.oddThing", value: "x", source: "tenant", editable: true, type: "Colour", scope: "Both", editableBy: "Dealer", enumValues: null, rowVersion: null },
      ],
    });
    const sender = row("Texting", "Texting sender name");
    expect(cells(sender)[2]).toBe("Set by the platform");
    expect(within(sender).getByText("Set by the platform. It cannot be changed here.")).toBeInTheDocument();
    expect(within(sender).queryByRole("button")).not.toBeInTheDocument();
    // Unknown keys go under Other with their raw key: a generic control for a known type, read-only for an unknown type.
    expect(screen.getByRole("heading", { level: 3, name: "Other" })).toBeInTheDocument();
    expect(within(row("Other", "sms.futureThing")).getByRole("button", { name: /^Change/ })).toBeInTheDocument();
    const odd = row("Other", "email.oddThing");
    expect(within(odd).queryByRole("button")).not.toBeInTheDocument();
    expect(within(odd).getByText("This console cannot change this kind of setting.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Conflict_keeps_the_typed_value", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "Maple Motors Group");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Rebrand");
    fake.touch("sms.senderName", null, "Someone Else Motors");
    const someoneElse = fake.rows().find((r) => r.key === "sms.senderName" && r.rooftopId === null)?.rowVersion ?? "";
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("Someone else changed this setting while you were working. Nothing was saved.")).toBeInTheDocument();
    expect(value).toHaveValue("Maple Motors Group");
    expect(await axe(document.body)).toHaveNoViolations();

    // Reload reads the list again; the next save sends the new version.
    await user.click(within(box).getByRole("button", { name: "Reload" }));
    expect(await within(box).findByText("Reloaded. Check the value now shown, then save again.")).toBeInTheDocument();
    expect(within(box).getByText(/Now: Someone Else Motors\./)).toBeInTheDocument();
    expect(value).toHaveValue("Maple Motors Group");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(cells(row("Texting", "Texting sender name"))[0]).toBe("Maple Motors Group");
    });
    const touched = fake.rows().find((r) => r.key === "sms.senderName" && r.rooftopId === null);
    expect(fake.writes).toHaveLength(2);
    // The retry sent the version Reload read (the someone-else version), not the one the panel opened with.
    expect(fake.writes[1]?.ifMatch).toBe(`"${someoneElse}"`);
    expect(touched?.value).toBe("Maple Motors Group");
  });

  it("A_value_created_meanwhile_is_a_conflict_too", async () => {
    const { fake, user } = await open({}, { path: paths.dealerSettings(tenantId, south) });
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "20");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Busy store");
    fake.touch("LeadResponseSlaMinutes", south, "25"); // someone gives the store its own value first
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("Someone else changed this setting while you were working. Nothing was saved.")).toBeInTheDocument();
    expect(fake.writes[0]?.ifMatch).toBeNull();
    expect(value).toHaveValue("20");
  });

  it("Time_zone_change_refreshes_the_dealer", async () => {
    const { fake, dealerFake, user } = await open();
    const before = dealerFake.detailRequests();
    await user.click(within(row("Business details", "Time zone")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    await user.selectOptions(within(box).getByRole("combobox", { name: /New value/ }), "Central Standard Time");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Dealer moved");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(dealerFake.detailRequests()).toBeGreaterThan(before);
    });
    expect(fake.writes[0]).toMatchObject({ key: "TimeZone", value: "Central Standard Time" });
  });

  it("A_store_only_setting_clears_back_to_the_default", async () => {
    // Final review D-m6: a store-only setting has no group value.
    await open({ rows: [...baseRows(), settingRow("email.senderDisplayName", "Maple North Email", north)] }, { path: paths.dealerSettings(tenantId, north) });
    const button = within(row("Email", "Email sender name")).getByRole("button", { name: /^Clear back/ });
    expect(button).toHaveAccessibleName("Clear back to the default for email sender name for Example North Store");
    const user = userEvent.setup();
    await user.click(button);
    const clear = panel();
    expect(within(clear).getByRole("button", { name: "Clear back to the default" })).toBeInTheDocument();
    expect(within(clear).getByText("Why the store should follow the default. It is kept in the record with your name.")).toBeInTheDocument();
    expect(within(clear).queryByText(/group value/)).not.toBeInTheDocument();
  });

  it("Lead_source_add_and_remove_need_reasons", async () => {
    const { app, fake, user } = await open();
    const invalidate = vi.spyOn(app.queryClient, "invalidateQueries");
    const approved = table("Approved lead sources");
    expect(within(approved).getByRole("rowheader", { name: "Example Web Leads" })).toBeInTheDocument();
    expect(within(approved).getByText("15 Nov 2026, added by you")).toBeInTheDocument();
    expect(screen.getByText(/The contract allows third-party lead consent\. The approved names are part of the texting campaign's registered opt-in wording/)).toBeInTheDocument();

    // Add: only sources not yet approved are offered; a reason is required.
    await user.click(screen.getByRole("button", { name: "Add a lead source" }));
    const add = screen.getByRole("region", { name: "Add an approved lead source" });
    const select = within(add).getByRole("combobox", { name: /Lead source/ });
    expect(within(select).getAllByRole("option").map((o) => o.textContent)).toEqual(["Choose a lead source", "Example Referrals", "Example Auto Show"]);
    await user.selectOptions(select, sources.referrals.id);
    await user.click(within(add).getByRole("button", { name: "Add lead source" }));
    expect(await within(add).findByText("Enter a reason, up to 500 characters.")).toBeInTheDocument();
    expect(fake.leadSourceWrites).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(within(add).getByRole("textbox", { name: /Reason/ }), "Contract C-EXAMPLE-2");
    await user.click(within(add).getByRole("button", { name: "Add lead source" }));
    expect(await within(approved).findByRole("rowheader", { name: "Example Referrals" })).toBeInTheDocument();
    expect(fake.leadSourceWrites[0]).toEqual({ method: "POST", leadSourceId: sources.referrals.id, ifMatch: null, reason: "Contract C-EXAMPLE-2" });
    expect((await toasts()).getByText("Example Referrals was added to the approved lead sources.")).toBeInTheDocument();
    // The contract limits tab's count is refreshed too.
    expect(invalidate).toHaveBeenCalledWith({ queryKey: [...dealerKey(tenantId), "limits", "consentSources"] });

    // Remove: a dialog that says what removing does; a reason is required; If-Match from the row.
    const version = fake.approved().find((a) => a.leadSourceId === sources.web.id)?.rowVersion ?? "";
    await user.click(within(approved).getByRole("button", { name: "Remove Example Web Leads" }));
    const dialog = await screen.findByRole("dialog", { name: "Remove Example Web Leads?" });
    expect(dialog).toHaveAccessibleDescription("Texts that rely on consent from this source's leads will be refused from now on. Consent already recorded is kept.");
    await user.click(within(dialog).getByRole("button", { name: "Remove lead source" }));
    expect(await within(dialog).findByText("Enter a reason, up to 500 characters.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Contract ended");
    await user.click(within(dialog).getByRole("button", { name: "Remove lead source" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(fake.leadSourceWrites[1]).toEqual({ method: "DELETE", leadSourceId: sources.web.id, ifMatch: `"${version}"`, reason: "Contract ended" });
    await waitFor(() => {
      expect(within(approved).queryByRole("rowheader", { name: "Example Web Leads" })).not.toBeInTheDocument();
    });
  });

  it("Lead_source_already_removed_or_added_by_someone_else_is_said_plainly", async () => {
    const { fake, user } = await open();
    await user.click(within(table("Approved lead sources")).getByRole("button", { name: "Remove Example Web Leads" }));
    fake.removeApproved(sources.web.id);
    const dialog = await screen.findByRole("dialog");
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Contract ended");
    await user.click(within(dialog).getByRole("button", { name: "Remove lead source" }));
    expect(await screen.findByTestId("lead-sources-announcer")).toHaveTextContent("That lead source was already removed from the approved list.");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();

    fake.answerLeadSourceWritesWith(() => problemResponse(409, "conflict", "The lead source is already on the allowlist."));
    await user.click(screen.getByRole("button", { name: "Add a lead source" }));
    const add = screen.getByRole("region", { name: "Add an approved lead source" });
    await user.selectOptions(within(add).getByRole("combobox", { name: /Lead source/ }), sources.show.id);
    await user.type(within(add).getByRole("textbox", { name: /Reason/ }), "Contract C-EXAMPLE-3");
    await user.click(within(add).getByRole("button", { name: "Add lead source" }));
    expect(await screen.findByTestId("lead-sources-announcer")).toHaveTextContent("That lead source is already approved.");
  });

  it("Removing_a_lead_source_sends_the_version_pinned_when_remove_was_pressed", async () => {
    // Final review D-I1: someone else removes and approves the source again while the dialog is open, and the list is read again
    // behind it. Confirming must not delete their fresh approval: the pinned version is sent and refused.
    const { app, fake, user } = await open();
    const pinned = fake.approved().find((a) => a.leadSourceId === sources.web.id)?.rowVersion ?? "";
    await user.click(within(table("Approved lead sources")).getByRole("button", { name: "Remove Example Web Leads" }));
    const dialog = await screen.findByRole("dialog", { name: "Remove Example Web Leads?" });
    fake.reapprove(sources.web.id);
    const fresh = fake.approved().find((a) => a.leadSourceId === sources.web.id)?.rowVersion ?? "";
    expect(fresh).not.toBe(pinned);
    await act(async () => {
      await app.queryClient.invalidateQueries({ queryKey: leadSourcesKey(tenantId) });
    });
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Contract ended");
    await user.click(within(dialog).getByRole("button", { name: "Remove lead source" }));
    expect(await screen.findByTestId("lead-sources-announcer")).toHaveTextContent(
      "Someone else changed this approved lead source. Check the list, then remove it again if that is still right.",
    );
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(fake.leadSourceWrites.map((w) => w.ifMatch)).toEqual([`"${pinned}"`]);
    expect(fake.approved().map((a) => a.leadSourceId)).toEqual([sources.web.id]);
    expect(within(table("Approved lead sources")).getByRole("rowheader", { name: "Example Web Leads" })).toBeInTheDocument();
  });

  it("Lead_source_results_that_arrive_after_leaving_the_tab_are_said_by_a_toast", async () => {
    // Final review D-m9: as the other panels do. The person goes to Contract limits and back first, so the browser's Forward button
    // can leave the tab while the dialog is open.
    const { fake, user } = await open({}, { back: true });
    server.use(...fakeLimits(tenantId).handlers);
    await user.click(within(screen.getByRole("navigation", { name: "Dealer sections" })).getByRole("link", { name: "Contract limits" }));
    await screen.findByRole("heading", { level: 2, name: "Contract limits" });
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await screen.findByRole("table", { name: "Approved lead sources" });
    let release: () => void = () => undefined;
    fake.answerLeadSourceWritesWith(
      () =>
        new Promise<Response>((resolve) => {
          release = () => {
            resolve(new Response(null, { status: 204 }));
          };
        }),
    );
    await user.click(within(table("Approved lead sources")).getByRole("button", { name: "Remove Example Web Leads" }));
    const dialog = await screen.findByRole("dialog");
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Contract ended");
    await user.click(within(dialog).getByRole("button", { name: "Remove lead source" }));
    await waitFor(() => {
      expect(fake.leadSourceWrites).toHaveLength(1);
    });
    fireEvent.click(screen.getByText("Test forward"));
    await screen.findByRole("heading", { level: 2, name: "Contract limits" });
    release();
    expect((await toasts()).getByText("Example Web Leads was removed from the approved lead sources.")).toBeInTheDocument();
  });

  it("Lead_source_reasons_show_the_shared_character_count", async () => {
    // Final review D-m7: every reason field counts toward the same limit.
    const { user } = await open();
    await user.click(within(table("Approved lead sources")).getByRole("button", { name: "Remove Example Web Leads" }));
    const dialog = await screen.findByRole("dialog");
    await user.click(within(dialog).getByRole("textbox", { name: /Reason/ }));
    await user.paste("x".repeat(460));
    expect(within(dialog).getByText("460 of 500 characters")).toBeInTheDocument();
    expect(within(dialog).getByTestId("character-count-announcer")).toHaveTextContent("40 characters left");
  });

  it("Lead_sources_without_the_contract_limit_or_without_sources", async () => {
    await open({ entitlements: [], leadSources: [], approved: [] });
    expect(screen.getByText(/The contract does not allow third-party lead consent, so this list has no effect until it does\./)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "See Contract limits" })).toHaveAttribute("href", paths.dealerLimits(tenantId));
    expect(await screen.findByText("This dealer has no lead sources yet. A lead source appears here after the first lead arrives from it.")).toBeInTheDocument();
    expect(within(table("Approved lead sources")).getByText("No lead sources are approved.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Add a lead source" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Closed_dealer_is_read_only", async () => {
    await open({}, { tenant: dealer({ status: "Closed" }), path: paths.dealerSettings(tenantId, north) });
    expect(screen.getByText("This dealer is closed, so its settings cannot be changed.")).toBeInTheDocument();
    expect(cells(row("Texting", "Texting sender name")).slice(0, 2)).toEqual(["Maple North", "Example North Store"]);
    for (const name of ["Sending hours", "Texting", "Email", "Campaigns", "Leads and appointments", "Business details", "Approved lead sources"]) {
      expect(within(table(name)).queryByRole("button")).not.toBeInTheDocument();
    }
    expect(screen.queryByRole("button", { name: "Add a lead source" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_change_behind_an_open_panel_is_never_overwritten", async () => {
    const { app, fake, user } = await open();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "Maple Motors Group");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Rebrand");
    // Someone else changes it, and the page reads the list again in the background.
    fake.touch("sms.senderName", null, "Someone Else Motors");
    await app.queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
    expect(await within(box).findByText(/It is now Someone Else Motors\./, { selector: "p" })).toBeInTheDocument();
    // "Now" and the summary still describe what the panel opened with.
    expect(within(box).getByText(/Now: Maple Motors\./)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(fake.writes).toHaveLength(0);
    expect(value).toHaveValue("Maple Motors Group");

    // Reload re-pins: the next save sends the new version.
    await user.click(within(box).getByRole("button", { name: "Reload" }));
    expect(within(box).queryByRole("button", { name: "Reload" })).not.toBeInTheDocument();
    expect(within(box).getByText("Texting sender name for the whole group changes from Someone Else Motors to Maple Motors Group. Stores with their own value keep it.")).toBeInTheDocument();
    const version = fake.rows().find((r) => r.key === "sms.senderName" && r.rooftopId === null)?.rowVersion ?? "";
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(fake.writes[0]?.ifMatch).toBe(`"${version}"`);
  });

  it("A_change_behind_an_open_clear_panel_is_never_overwritten", async () => {
    const { app, fake, user } = await open({}, { path: paths.dealerSettings(tenantId, north) });
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Clear back to the group value/ }));
    const box = panel();
    await within(box).findByText("Example North Store's own value (Maple North) is removed. The store then follows the group value: Maple Motors.");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Tidy up");
    fake.touch("sms.senderName", north, "North Again");
    await app.queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
    expect(await within(box).findByText(/^The store's own value is now North Again/, { selector: "p" })).toBeInTheDocument();
    await user.click(within(box).getByRole("button", { name: "Clear back to the group value" }));
    expect(fake.writes).toHaveLength(0);
    await user.click(within(box).getByRole("button", { name: "Reload" }));
    expect(within(box).getByText("Example North Store's own value (North Again) is removed. The store then follows the group value: Maple Motors.")).toBeInTheDocument();
    const version = fake.rows().find((r) => r.key === "sms.senderName" && r.rooftopId === north)?.rowVersion ?? "";
    await user.click(within(box).getByRole("button", { name: "Clear back to the group value" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(fake.writes[0]?.ifMatch).toBe(`"${version}"`);
  });

  it("A_change_to_the_group_value_behind_an_open_clear_panel_is_noticed", async () => {
    const { app, fake, user } = await open({}, { path: paths.dealerSettings(tenantId, north) });
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Clear back to the group value/ }));
    const box = panel();
    await within(box).findByText("Example North Store's own value (Maple North) is removed. The store then follows the group value: Maple Motors.");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Tidy up");
    const ownVersion = fake.rows().find((r) => r.key === "sms.senderName" && r.rooftopId === north)?.rowVersion ?? "";
    // Only the group value changes: the store's row is untouched.
    fake.touch("sms.senderName", null, "Maple Group Renamed");
    await app.queryClient.invalidateQueries({ queryKey: settingsKey(tenantId) });
    expect(await within(box).findByText(/and the group value is Maple Group Renamed/, { selector: "p" })).toBeInTheDocument();
    await user.click(within(box).getByRole("button", { name: "Clear back to the group value" }));
    expect(fake.writes).toHaveLength(0);
    await user.click(within(box).getByRole("button", { name: "Reload" }));
    expect(within(box).getByText("Example North Store's own value (Maple North) is removed. The store then follows the group value: Maple Group Renamed.")).toBeInTheDocument();
    await user.click(within(box).getByRole("button", { name: "Clear back to the group value" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(fake.writes[0]?.ifMatch).toBe(`"${ownVersion}"`);
  });

  it("The_clear_panel_reads_the_group_value_again_when_it_opens", async () => {
    const { fake, user } = await open({}, { path: paths.dealerSettings(tenantId, north) });
    const before = fake.listRequests.filter((level) => level === "group").length;
    fake.touch("sms.senderName", null, "Maple Group Renamed"); // the page's copy of the group list is now out of date
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Clear back to the group value/ }));
    expect(
      await within(panel()).findByText("Example North Store's own value (Maple North) is removed. The store then follows the group value: Maple Group Renamed."),
    ).toBeInTheDocument();
    expect(fake.listRequests.filter((level) => level === "group").length).toBeGreaterThan(before);
  });

  it("Back_during_a_save_does_not_leave_the_page_busy", async () => {
    const { app, fake, user } = await open({}, { back: true });
    await user.selectOptions(screen.getByRole("combobox", { name: /Show settings for/ }), north);
    await screen.findByText("Maple North");
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "20");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Busy store");
    let release: () => void = () => undefined;
    fake.answerWritesWith(async () => {
      await new Promise<void>((resolve) => {
        release = resolve;
      });
      return new Response(null, { status: 204 });
    });
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(screen.getByRole("combobox", { name: /Show settings for/ })).toBeDisabled();
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerSettings(tenantId));
    });
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: /Show settings for/ })).toBeEnabled();
    expect(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ })).not.toHaveAttribute("aria-disabled");
    release();
    // Forward does not bring the panel back.
    await user.click(screen.getByRole("button", { name: "Test forward" }));
    await screen.findByText("Maple North");
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
  });

  it("Back_and_forward_without_a_save_do_not_reopen_a_panel_or_move_focus", async () => {
    const { app, user } = await open({}, { back: true });
    await user.selectOptions(screen.getByRole("combobox", { name: /Show settings for/ }), north);
    await screen.findByText("Maple North");
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    expect(panel()).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Test back" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerSettings(tenantId));
    });
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    const forward = screen.getByRole("button", { name: "Test forward" });
    await user.click(forward);
    await screen.findByText("Maple North");
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    expect(forward).toHaveFocus();
  });

  it("The_same_value_is_not_sent_unless_it_becomes_the_stores_own", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    let box = panel();
    expect(within(box).getByText("This is already the value.")).toBeInTheDocument();
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Checking");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("This is already the value. Nothing was sent.")).toBeInTheDocument();
    expect(fake.writes).toHaveLength(0);
    await user.click(within(box).getByRole("button", { name: "Cancel" }));

    // At a store, the group's 9:00 AM made the store's own: allowed, and said exactly.
    await user.selectOptions(screen.getByRole("combobox", { name: /Show settings for/ }), north);
    await screen.findByText("Maple North");
    await user.click(within(row("Sending hours", "Sending starts")).getByRole("button", { name: /^Change/ }));
    box = panel();
    expect(
      within(box).getByText(
        "Sending starts for Example North Store stays 9:00 AM (Eastern Time), but as the store's own value: it will no longer follow the group value.",
      ),
    ).toBeInTheDocument();
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Pin the store's hours");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(fake.writes[0]).toMatchObject({ key: "QuietHoursStart", rooftopId: north, value: "09:00", ifMatch: null });
  });

  it("The_summary_keeps_an_address_on_its_lines_and_text_is_never_cut_off", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Business details", "Postal address")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const address = within(box).getByRole("textbox", { name: /New value/ });
    expect(address).not.toHaveAttribute("maxlength");
    await user.type(address, "1 Example Street{Enter}Springfield");
    const summary = within(box).getByText(/^Postal address for the whole group changes from Not set/);
    expect(summary.textContent).toContain("1 Example Street\nSpringfield.");
    // A sender name longer than its limit is kept as typed and refused with the count in words.
    await user.click(within(box).getByRole("button", { name: "Cancel" }));
    await user.click(within(row("Texting", "Texting sender name")).getByRole("button", { name: /^Change/ }));
    const name = within(panel()).getByRole("textbox", { name: /New value/ });
    await user.clear(name);
    await user.click(name);
    await user.paste("x".repeat(55));
    expect(name).toHaveValue("x".repeat(55));
    expect(within(panel()).getByText("55 of 50 characters")).toBeInTheDocument();
    await user.type(within(panel()).getByRole("textbox", { name: /Reason/ }), "Too long");
    await user.click(within(panel()).getByRole("button", { name: "Save change" }));
    expect(await within(panel()).findByText("Use at most 50 characters.")).toBeInTheDocument();
    expect(fake.writes).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Suspended_dealer_is_editable", async () => {
    const { fake, user } = await open({}, { tenant: dealer({ status: "Suspended" }) });
    expect(screen.queryByText("This dealer is closed, so its settings cannot be changed.")).not.toBeInTheDocument();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "45");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "While suspended");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(fake.writes).toHaveLength(1);
    });
    expect(screen.getByRole("button", { name: "Add a lead source" })).toBeInTheDocument();
  });

  it("A_double_submit_sends_one_request", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Leads and appointments", "Lead response target")).getByRole("button", { name: /^Change/ }));
    const box = panel();
    const value = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(value);
    await user.type(value, "45");
    await user.type(within(box).getByRole("textbox", { name: /Reason/ }), "Faster");
    await user.dblClick(within(box).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    });
    expect(fake.writes).toHaveLength(1);
  });

  it("Template_and_cut_short_lead_source_list_are_said_in_words", async () => {
    const many = Array.from({ length: 4 }, (_, i) => leadSource(10 + i, `Example Source ${String(i + 1)}`));
    await open({
      rows: [...baseRows(), settingRow("AppointmentReminderTemplateId", "00000000-0000-4000-8000-000000000777")],
      leadSources: many,
      leadSourceCap: 2,
      approved: [approvedSource(1, many[0] ?? sources.web), approvedSource(2, many[1] ?? sources.web)],
    });
    expect(cells(row("Leads and appointments", "Appointment reminder message"))[0]).toBe("Chosen");
    // The server's first two include both approved sources: nothing can be offered, and staff are told why.
    expect(
      await screen.findByText("Only the first 2 of the dealer's 4 lead sources (by name) can be offered here. Ask engineering for one that is not listed."),
    ).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Add a lead source" })).not.toBeInTheDocument();
  });

  it("A_failed_lead_source_read_shows_an_error", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...fakeDealer(dealer()).handlers);
    server.use(...fakeSettings(tenantId, { rows: baseRows() }).handlers);
    server.use(http.get("/ops/tenants/:tenantId/third-party-consent-sources", () => problemResponse(500, "server-error", "Server error")));
    renderApp(paths.dealerSettings(tenantId), undefined, {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    });
    expect(await screen.findByText("The approved lead sources could not be loaded.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_read_shows_an_error_with_try_again", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...fakeDealer(dealer()).handlers);
    server.use(...fakeSettings(tenantId, { listResponse: () => problemResponse(500, "server-error", "Server error") }).handlers);
    renderApp(paths.dealerSettings(tenantId), undefined, {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    });
    expect(await screen.findByText("The settings could not be loaded.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Try again" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
