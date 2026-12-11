import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { Profiler } from "react";
import { act, fireEvent } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { fakeAccountServer } from "../../test/fakeAccount";
import {
  connection,
  consentSource,
  entitlement,
  fakeEntitlementId,
  fakeLimits,
  usage,
  type Connection,
  type Entitlement,
  type FakeLimitsOptions,
  type RooftopUsage,
} from "../../test/fixtures/limits";
import { fakeDealer, fakeRooftopId, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { DealerLayout } from "../dealers/DealerLayout";
import { ContractLimitsPage } from "./ContractLimitsPage";

const tenantId = fakeTenantId(21);
const north = fakeRooftopId(1); // "Example North Store"
const south = fakeRooftopId(2); // "Example South Store"
const now = fakeServerNow; // 10 Dec 2026, 3 pm UTC

const ids = {
  smsIncluded: fakeEntitlementId(1),
  smsAllowance: fakeEntitlementId(2),
  smsAllowanceNorth: fakeEntitlementId(3),
  numbers: fakeEntitlementId(4),
  smsAccount: fakeEntitlementId(5),
  consent: fakeEntitlementId(6),
  emailIncluded: fakeEntitlementId(7),
  emailAllowance: fakeEntitlementId(8),
  smsAllowanceRenewal: fakeEntitlementId(9),
};

function contract(): Entitlement[] {
  return [
    entitlement({ id: ids.smsIncluded, key: "sms.included", value: "true" }),
    entitlement({ id: ids.smsAllowance, key: "sms.monthlyAllowance", value: "10000", effectiveTo: "2027-01-01T00:00:00Z" }),
    entitlement({ id: ids.smsAllowanceNorth, key: "sms.monthlyAllowance", value: "2500", rooftopId: north }),
    entitlement({ id: ids.numbers, key: "sms.numbersPerRooftop", value: "1" }),
    entitlement({ id: ids.smsAccount, key: "sms.dealerOwnedAccount", value: "false" }),
    entitlement({ id: ids.consent, key: "sms.allowThirdPartyLeadConsent", value: "true", effectiveFrom: "2026-11-15T00:00:00Z" }),
    entitlement({ id: ids.emailIncluded, key: "email.included", value: "true" }),
    entitlement({ id: ids.emailAllowance, key: "email.monthlyAllowance", value: "50000" }),
    entitlement({
      id: ids.smsAllowanceRenewal,
      key: "sms.monthlyAllowance",
      value: "15000",
      effectiveFrom: "2027-01-01T00:00:00Z",
      reason: "2027 renewal",
      contractRef: "MSA-2027-RENEWAL",
    }),
  ];
}

function usageRows({ southTexts = 8214, dealerOwned = false } = {}): RooftopUsage[] {
  const sms = (units: number, allowance: number) => usage("Sms", units, allowance, dealerOwned ? { blocksAtAllowance: false } : {});
  return [
    { rooftopId: null, usage: [sms(0, 10000), usage("Email", 0, 50000)] },
    { rooftopId: north, usage: [sms(1030, 2500), usage("Email", 2000, 50000)] },
    { rooftopId: south, usage: [sms(southTexts, 10000), usage("Email", 11480, 50000)] },
  ];
}

function dealer(overrides: Partial<TenantDetail> = {}): TenantDetail {
  return tenantDetail({ id: tenantId, name: "Harbor Fictional Motors", ...overrides });
}

async function open(options: FakeLimitsOptions = {}, tenant: TenantDetail = dealer()) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeDealer(tenant).handlers);
  const fake = fakeLimits(tenantId, {
    entitlements: contract(),
    usage: usageRows(),
    consentSources: [consentSource(1), consentSource(2)],
    ...options,
  });
  server.use(...fake.handlers);
  const table = withRouteElement(
    withRouteElement(routes, routePatterns.dealer, <DealerLayout today={now} />),
    `${routePatterns.dealer}/limits`,
    <ContractLimitsPage now={() => now} />,
  );
  const app = renderApp(paths.dealerLimits(tenantId), undefined, { routes: table });
  await screen.findByRole("table", { name: "Texting" });
  return { app, fake, user: userEvent.setup() };
}

/** Opens the page with one clock for the page, the layout's today and the fake server, which the test can move on. */
async function openAt(clock: { now: Date }, options: FakeLimitsOptions = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeDealer(dealer()).handlers);
  const fake = fakeLimits(tenantId, { entitlements: contract(), usage: usageRows(), now: () => clock.now, ...options });
  server.use(...fake.handlers);
  renderApp(paths.dealerLimits(tenantId), undefined, {
    routes: withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={clock.now} />),
      `${routePatterns.dealer}/limits`,
      <ContractLimitsPage now={() => clock.now} />,
    ),
  });
  await screen.findByRole("table", { name: "Texting" });
  return { fake, user: userEvent.setup() };
}

const table = (name: string) => screen.getByRole("table", { name });
/** The table row whose row header (the limit's name) and "Applies to" cell match. */
function row(tableName: string, label: string, appliesTo = "Whole group"): HTMLElement {
  const rows = within(table(tableName)).getAllByRole("row").filter((r) => {
    const header = within(r).queryByRole("rowheader");
    return header !== null && header.textContent.startsWith(label) && within(r).queryAllByRole("cell")[1]?.textContent === appliesTo;
  });
  expect(rows, `${tableName}: ${label} / ${appliesTo}`).toHaveLength(1);
  return rows[0] as HTMLElement;
}
const form = () => screen.getByRole("region", { name: /^Change / });
const toasts = async () => within(await screen.findByRole("region", { name: "Notifications" }));

async function fillAndSave(
  user: ReturnType<typeof userEvent.setup>,
  { value, select, contractRef = "MSA-2027-014", reason = "Renewal signed" }: { value?: string; select?: string; contractRef?: string; reason?: string },
) {
  const box = form();
  if (value !== undefined) {
    const input = within(box).getByRole("textbox", { name: /New value/ });
    await user.clear(input);
    await user.type(input, value);
  }
  if (select !== undefined) await user.selectOptions(within(box).getByRole("combobox", { name: /New value/ }), select);
  await user.type(within(box).getByRole("textbox", { name: /Contract reference/ }), contractRef);
  await user.type(within(box).getByRole("textbox", { name: /Reason/ }), reason);
  await user.click(within(box).getByRole("button", { name: "Save change" }));
}

describe("ContractLimitsPage", () => {
  it("Lists_limits_by_group_with_store_overrides", async () => {
    await open();
    expect(screen.getByRole("heading", { level: 3, name: "Texting" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Email" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "At the allowance" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Scheduled changes" })).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Other" })).not.toBeInTheDocument();
    expect(within(table("Texting")).getAllByRole("columnheader").map((h) => h.textContent)).toEqual([
      "Limit",
      "Value",
      "Applies to",
      "In effect",
      "Change",
    ]);

    expect(within(row("Texting", "Texting included")).getByText("Yes")).toBeInTheDocument();
    expect(within(row("Texting", "Texting included")).getByText("1 Nov 2026")).toBeInTheDocument();
    expect(within(row("Texting", "Monthly text allowance")).getByText("10,000 texts")).toBeInTheDocument();
    expect(within(row("Texting", "Monthly text allowance")).getByText("1 Nov 2026 to 1 Jan 2027")).toBeInTheDocument();
    // A store override is its own row.
    const override = row("Texting", "Monthly text allowance", "Example North Store");
    expect(within(override).getByText("2,500 texts")).toBeInTheDocument();
    expect(within(override).getByRole("button", { name: "Change monthly text allowance for Example North Store" })).toBeInTheDocument();
    // On the default: no period.
    expect(within(row("Texting", "Separate sub-account per store")).getByText("No")).toBeInTheDocument();
    expect(within(row("Texting", "Separate sub-account per store")).getByText("Default")).toBeInTheDocument();
    expect(within(row("Texting", "Account")).getByText("Managed by DealerDynamo")).toBeInTheDocument();
    expect(within(row("Texting", "Third-party lead consent")).getByText("2 approved lead sources")).toBeInTheDocument();
    // The limit the platform does not act on yet: shown, never changed.
    const campaign = row("Texting", "Texting campaign per store");
    expect(within(campaign).getByText("Cannot be changed yet.")).toBeInTheDocument();
    expect(within(campaign).queryByRole("button")).not.toBeInTheDocument();

    expect(within(row("Email", "Monthly email allowance")).getByText("50,000 emails")).toBeInTheDocument();
    expect(within(row("At the allowance", "Block essential messages too")).getByText("Default")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Allowance_shows_usage_and_warns_at_80_percent", async () => {
    const { user } = await open();
    expect(screen.getAllByText("Usage is for December 2026, the current month.")).toHaveLength(2);
    // One usage line per store the row governs: the group row governs South (North has its own).
    const group = row("Texting", "Monthly text allowance");
    const southBar = within(group).getByRole("progressbar", { name: "Texts used this month at Example South Store" });
    expect(southBar).toHaveAttribute("aria-valuetext", "8,214 used, 82%");
    expect(within(group).queryByRole("progressbar", { name: /Example North Store/ })).not.toBeInTheDocument();
    const northBar = within(row("Texting", "Monthly text allowance", "Example North Store")).getByRole("progressbar");
    expect(northBar).toHaveAttribute("aria-valuetext", "1,030 used, 41%");

    expect(screen.getByText("Texting is at 82% of this month's allowance at Example South Store.")).toBeInTheDocument();
    expect(screen.queryByText(/Email is at/)).not.toBeInTheDocument();

    // "Raise the allowance" opens the change form for the level that governs that store: the whole group.
    await user.click(screen.getByRole("button", { name: "Raise the allowance for Example South Store" }));
    const box = form();
    expect(within(box).getByRole("heading", { level: 4, name: "Change monthly text allowance" })).toHaveFocus();
    expect(within(box).getByRole("combobox", { name: /Applies to/ })).toHaveValue("");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Allowance_at_100_percent_says_at_the_allowance_and_no_limit_has_no_bar", async () => {
    const rows = usageRows({ southTexts: 10250 });
    rows[1] = { rooftopId: north, usage: [usage("Sms", 640, null), usage("Email", 0, 0)] };
    await open({
      usage: rows,
      entitlements: contract().map((e) => (e.id === ids.smsAllowanceNorth ? { ...e, value: "0" } : e)),
    });
    const group = row("Texting", "Monthly text allowance");
    expect(within(group).getByRole("progressbar")).toHaveAttribute("aria-valuetext", "10,250 used, 102%. At the allowance");
    expect(screen.getByText("Texting is at the allowance at Example South Store (102%).")).toBeInTheDocument();
    const unlimited = row("Texting", "Monthly text allowance", "Example North Store");
    expect(within(unlimited).getByText("No limit")).toBeInTheDocument();
    expect(within(unlimited).getByText("Example North Store: no limit, 640 used")).toBeInTheDocument();
    expect(within(unlimited).queryByRole("progressbar")).not.toBeInTheDocument();
    expect(document.body.textContent).not.toMatch(/NaN|Infinity/);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Dealer_owned_allowance_says_never_blocked", async () => {
    await open({ usage: usageRows({ southTexts: 9100, dealerOwned: true }) });
    const group = row("Texting", "Monthly text allowance");
    expect(within(group).getByRole("progressbar")).toHaveAttribute("aria-valuetext", "9,100 used, 91%");
    expect(within(group).getByText("Usage is counted but never blocked.")).toBeInTheDocument();
    expect(screen.queryByText(/Texting is at/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Raise the allowance/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Account_rows_lock_once_connected", async () => {
    const connections: Connection[] = [connection("Sms", { status: "Disabled" })];
    await open({ connections });
    const texting = row("Texting", "Account");
    expect(within(texting).getByText("Set during onboarding. Changing it needs engineering.")).toBeInTheDocument();
    expect(within(texting).queryByRole("button")).not.toBeInTheDocument();
    // Email has no connection yet: changeable like any other limit.
    expect(within(row("Email", "Account")).getByRole("button", { name: "Change account for the whole group" })).toBeInTheDocument();
    // Final review D-m4: the contract value stays as it is, and a line says what the connection decides.
    expect(within(texting).getByText("Managed by DealerDynamo")).toBeInTheDocument();
    expect(within(texting).getByText("The connection decides: currently managed by DealerDynamo.")).toBeInTheDocument();
    expect(within(row("Email", "Account")).queryByText(/The connection decides/)).not.toBeInTheDocument();
  });

  it("A_dealer_connection_is_named_as_what_decides_the_account", async () => {
    await open({ connections: [connection("Sms", { ownership: "Dealer" })] });
    const texting = row("Texting", "Account");
    expect(within(texting).getByText("Managed by DealerDynamo")).toBeInTheDocument();
    expect(within(texting).getByText("The connection decides: currently the dealer's own account.")).toBeInTheDocument();
  });

  it("A_change_that_started_today_shows_the_viewers_own_date", async () => {
    // Final review D-m3: a change saved "today" starts at that instant. At 9:30 pm in New York on 9 Dec it is already 10 Dec in UTC:
    // the row says 9 Dec (the viewer's date), while a start at 00:00 UTC keeps its UTC date.
    const entitlements = contract().map((e) => (e.id === ids.numbers ? { ...e, effectiveFrom: "2026-12-10T02:30:00Z" } : e));
    await open({ entitlements });
    expect(within(row("Texting", "Phone numbers per store")).getByRole("cell", { name: "9 Dec 2026" })).toBeInTheDocument();
    expect(within(row("Texting", "Texting included")).getByRole("cell", { name: "1 Nov 2026" })).toBeInTheDocument();
  });

  it("Limit_change_reason_shows_the_shared_character_count", async () => {
    // Final review D-m7.
    const { user } = await open();
    await user.click(within(row("Texting", "Separate sub-account per store")).getByRole("button"));
    await user.click(within(form()).getByRole("textbox", { name: /Reason/ }));
    await user.paste("x".repeat(501));
    expect(within(form()).getByText("501 of 500 characters")).toBeInTheDocument();
  });

  it("Change_grants_a_new_period_with_reason", async () => {
    const { fake, user } = await open();
    const opener = within(row("Texting", "Separate sub-account per store")).getByRole("button");
    await user.click(opener);
    expect(within(form()).getByRole("heading", { name: "Change separate sub-account per store" })).toHaveFocus();
    await fillAndSave(user, { select: "Yes", reason: "Store add-on signed" });

    expect((await toasts()).getByText("Separate sub-account per store changed to Yes for the whole group.")).toBeInTheDocument();
    expect(fake.writes).toEqual([
      {
        kind: "grant",
        ifMatch: null,
        body: {
          key: "sms.separateSubaccount",
          rooftopId: null,
          value: "true",
          effectiveFrom: now.toISOString(),
          effectiveTo: null,
          contractRef: "MSA-2027-014",
          reason: "Store add-on signed",
        },
      },
    ]);
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(within(row("Texting", "Separate sub-account per store")).getByText("10 Dec 2026")).toBeInTheDocument();
    });
    await waitFor(() => {
      expect(within(row("Texting", "Separate sub-account per store")).getByRole("button")).toHaveFocus();
    });
  });

  it("Change_to_a_limit_in_effect_is_one_replace_with_the_read_version", async () => {
    const { fake, user } = await open();
    const before = fake.entitlements().find((e) => e.id === ids.smsAllowance);
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    await fillAndSave(user, { value: "12,000" });
    await (await toasts()).findByText("Monthly text allowance changed to 12,000 texts for the whole group.");
    expect(fake.writes).toEqual([
      {
        kind: "replace",
        entitlementId: ids.smsAllowance,
        ifMatch: `"${before?.rowVersion ?? ""}"`,
        body: { value: "12000", effectiveFrom: now.toISOString(), contractRef: "MSA-2027-014", reason: "Renewal signed" },
      },
    ]);
    await waitFor(() => {
      expect(within(row("Texting", "Monthly text allowance")).getByText("12,000 texts")).toBeInTheDocument();
    });
  });

  it("Change_can_start_on_a_later_day_and_for_one_store", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Phone numbers per store")).getByRole("button"));
    const box = form();
    await user.selectOptions(within(box).getByRole("combobox", { name: /Applies to/ }), "Example South Store");
    await user.selectOptions(within(box).getByRole("combobox", { name: "Starts" }), "On a later date");
    const date = within(box).getByLabelText(/Start date/);
    expect(date).toHaveAttribute("min", "2026-12-12");
    await user.type(date, "2026-12-11");
    await fillAndSave(user, { value: "2" });
    expect(await within(box).findByText(/The earliest date you can choose is 12 Dec 2026/)).toBeInTheDocument();
    expect(fake.writes).toEqual([]);

    await user.clear(date);
    await user.type(date, "2027-02-01");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await (await toasts()).findByText("Phone numbers per store changed to 2 for Example South Store from 1 Feb 2027.");
    expect(fake.writes).toEqual([
      {
        kind: "grant",
        ifMatch: null,
        body: {
          key: "sms.numbersPerRooftop",
          rooftopId: south,
          value: "2",
          effectiveFrom: "2027-02-01T00:00:00Z",
          effectiveTo: null,
          contractRef: "MSA-2027-014",
          reason: "Renewal signed",
        },
      },
    ]);
    // It is scheduled, not in effect.
    expect(await screen.findByText("Phone numbers per store changes to 2 for Example South Store on 1 Feb 2027.")).toBeInTheDocument();
  });

  it("Form_checks_values_before_sending", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    const box = form();
    await user.type(within(box).getByRole("textbox", { name: /New value/ }), "12.5");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("Enter a whole number, 0 or more, with no decimals.")).toBeInTheDocument();
    expect(within(box).getByText("Enter the contract reference, up to 100 characters.")).toBeInTheDocument();
    expect(within(box).getByText("Enter a reason, up to 500 characters.")).toBeInTheDocument();
    expect(within(box).getByRole("textbox", { name: /New value/ })).toHaveFocus();
    expect(fake.writes).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();

    // Commas only as thousands separators.
    await user.clear(within(box).getByRole("textbox", { name: /New value/ }));
    await user.type(within(box).getByRole("textbox", { name: /New value/ }), "12,50");
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    expect(await within(box).findByText("Enter a whole number, 0 or more, with no decimals.")).toBeInTheDocument();
    expect(fake.writes).toEqual([]);

    // Cancel discards and gives focus back to the row's button.
    await user.click(within(box).getByRole("button", { name: "Cancel" }));
    expect(screen.queryByRole("region", { name: /^Change / })).not.toBeInTheDocument();
    expect(within(row("Texting", "Monthly text allowance")).getByRole("button")).toHaveFocus();
  });

  it("Scheduled_change_can_be_cancelled", async () => {
    const { fake, user } = await open();
    const list = screen.getByRole("list", { name: "Scheduled changes" });
    const item = within(list).getByRole("listitem");
    expect(within(item).getByText("Monthly text allowance changes to 15,000 texts for the whole group on 1 Jan 2027.")).toBeInTheDocument();
    expect(within(item).getByText("Reason: 2027 renewal. Contract reference: MSA-2027-RENEWAL.")).toBeInTheDocument();
    const renewal = fake.entitlements().find((e) => e.id === ids.smsAllowanceRenewal);

    await user.click(within(item).getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    expect(within(panel).getByRole("heading", { level: 4, name: "Cancel this scheduled change" })).toHaveFocus();
    // The outcome, worked out from the list before confirming: the current value carries on.
    expect(
      within(panel).getByText("It will not take effect. The current value of 10,000 texts for the whole group will continue after 1 Jan 2027."),
    ).toBeInTheDocument();
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    expect(await within(panel).findByText("Enter a reason, up to 500 characters.")).toBeInTheDocument();
    expect(fake.writes).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();

    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Renewal withdrawn");
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await (await toasts()).findByText(
      "The scheduled change to monthly text allowance was cancelled. The current value of 10,000 texts for the whole group will continue after 1 Jan 2027.",
    );
    expect(fake.writes).toEqual([
      { kind: "cancel", entitlementId: ids.smsAllowanceRenewal, ifMatch: `"${renewal?.rowVersion ?? ""}"`, body: { reason: "Renewal withdrawn" } },
    ]);
    expect(await screen.findByText("No changes are scheduled.")).toBeInTheDocument();
    // The earlier period carries on, open-ended.
    await waitFor(() => {
      expect(within(row("Texting", "Monthly text allowance")).getByText("1 Nov 2026")).toBeInTheDocument();
    });
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Scheduled changes" })).toHaveFocus();
    });
  });

  it("Cancelling_a_change_with_nothing_before_it_says_the_default_applies", async () => {
    const later = entitlement({ id: fakeEntitlementId(60), key: "sms.separateSubaccount", value: "true", effectiveFrom: "2027-02-01T00:00:00Z" });
    const { fake, user } = await open({ entitlements: [...contract().filter((e) => e.id !== ids.smsAllowanceRenewal), later] });
    await user.click(screen.getByRole("button", { name: "Cancel the change to separate sub-account per store on 1 Feb 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    expect(within(panel).getByText("It will not take effect. From 1 Feb 2027 the whole group stays on the default (No).")).toBeInTheDocument();
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Not bought");
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await (await toasts()).findByText(
      "The scheduled change to separate sub-account per store was cancelled. From 1 Feb 2027 the whole group stays on the default (No).",
    );
    expect(fake.writes.map((w) => w.kind)).toEqual(["cancel"]);
  });

  it("A_change_that_has_started_is_not_cancelled", async () => {
    const clock = { now: new Date("2026-12-31T23:50:00Z") };
    const { fake, user } = await openAt(clock);
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Too late");
    // The change starts while the panel is open: the page and the server agree on the clock.
    clock.now = new Date("2027-01-01T00:05:00Z");
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    const words = "That change has already started, so it can no longer be cancelled. Change the limit instead.";
    await waitFor(() => {
      expect(screen.getByTestId("scheduled-announcer")).toHaveTextContent(words);
    });
    expect(screen.queryByRole("region", { name: "Cancel this scheduled change" })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByText("No changes are scheduled.")).toBeInTheDocument();
    });
    expect(screen.getByRole("heading", { level: 3, name: "Scheduled changes" })).toHaveFocus();
    expect(screen.getAllByText(words).length).toBeGreaterThanOrEqual(1);
    expect(fake.writes).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Cancelling_a_change_someone_else_cancelled_says_so", async () => {
    const { fake, user } = await open();
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Withdrawn");
    // Someone else cancels it first (as the server would: ended at its start, the earlier period extended).
    fake.touch(ids.smsAllowanceRenewal, { effectiveTo: "2027-01-01T00:00:00Z" });
    fake.touch(ids.smsAllowance, { effectiveTo: null });
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await waitFor(() => {
      expect(screen.getByTestId("scheduled-announcer")).toHaveTextContent("Someone else already cancelled that change.");
    });
    expect(screen.queryByRole("region", { name: "Cancel this scheduled change" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Scheduled changes" })).toHaveFocus();
    expect(fake.writes.map((w) => w.kind)).toEqual(["cancel"]);
  });
  it("Limit_change_conflict_keeps_the_form", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    // Someone else changes the same period after the save's own fresh read: the server refuses with 412.
    fake.answerWritesWith(() => {
      fake.touch(ids.smsAllowance, { value: "11000" });
      return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
    });
    await fillAndSave(user, { value: "12000", reason: "Raised for the sale" });

    const box = form();
    const alert = await within(box).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this limit while you were working. Nothing was saved.");
    expect(alert).toHaveTextContent("Reload to see the latest values, then save again. What you typed is still here.");
    // Nothing was overwritten, and everything typed is kept.
    expect(fake.entitlements().find((e) => e.id === ids.smsAllowance)?.value).toBe("11000");
    expect(within(box).getByRole("textbox", { name: /New value/ })).toHaveValue("12000");
    expect(within(box).getByRole("textbox", { name: /Contract reference/ })).toHaveValue("MSA-2027-014");
    expect(within(box).getByRole("textbox", { name: /Reason/ })).toHaveValue("Raised for the sale");
    expect(await axe(document.body)).toHaveNoViolations();

    fake.answerWritesWith(undefined);
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    const notice = await within(box).findByText("Reloaded. The value is now 11,000 texts. Check your change and save again.");
    expect(notice.closest("[tabindex='-1']")).toHaveFocus();
    expect(within(row("Texting", "Monthly text allowance")).getByText("11,000 texts")).toBeInTheDocument();
    expect(within(box).getByRole("textbox", { name: /New value/ })).toHaveValue("12000");
    expect(within(box).getByText(/from 11,000 texts to 12,000 texts/)).toBeInTheDocument();

    // Saving again sends the version just read.
    const latest = fake.entitlements().find((e) => e.id === ids.smsAllowance);
    await user.click(within(box).getByRole("button", { name: "Save change" }));
    await (await toasts()).findByText("Monthly text allowance changed to 12,000 texts for the whole group.");
    expect(fake.writes.map((w) => w.ifMatch)).toEqual([expect.any(String), `"${latest?.rowVersion ?? ""}"`]);
  });

  it("Change_made_meanwhile_is_caught_before_sending", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    fake.touch(ids.smsAllowance, { value: "11000" });
    await fillAndSave(user, { value: "12000" });
    const notice = await within(form()).findByText("What will be saved has changed. Check it, then save again.");
    expect(notice.closest("[tabindex='-1']")).toHaveFocus();
    const changed =
      "Changes the monthly text allowance for Harbor Fictional Motors (whole group) from 11,000 texts to 12,000 texts, starting today, until 1 Jan 2027, when the scheduled change to 15,000 texts starts.";
    expect(within(form()).getAllByText(changed)).toHaveLength(2); // in the notice and as the summary above Save
    expect(fake.writes).toEqual([]);
    await user.click(within(form()).getByRole("button", { name: "Save change" }));
    await (await toasts()).findByText("Monthly text allowance changed to 12,000 texts for the whole group.");
    expect(fake.writes).toHaveLength(1);
  });

  it("A_failed_re_read_keeps_the_form_and_sends_nothing", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    fake.answerListWith(() => HttpResponse.error());
    await fillAndSave(user, { value: "12000", reason: "Raised" });
    const alert = await within(form()).findByRole("alert");
    expect(alert).toHaveTextContent("Nothing was sent, because the latest values of this limit could not be checked.");
    expect(within(form()).getByRole("textbox", { name: /New value/ })).toHaveValue("12000");
    expect(within(form()).getByRole("textbox", { name: /Reason/ })).toHaveValue("Raised");
    expect(screen.getByRole("table", { name: "Texting" })).toBeInTheDocument();
    expect(fake.writes).toEqual([]);
  });

  it("A_failed_refresh_keeps_the_tables_and_the_form_with_a_warning", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    fake.answerWritesWith(() => problemResponse(412, "precondition-failed", "The resource was changed by someone else."));
    await fillAndSave(user, { value: "12000" });
    const alert = await within(form()).findByRole("alert");
    fake.answerListWith(() => problemResponse(500, "server-error", "Server error"));
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    const refreshWords = "The contract limits could not be refreshed, so what is shown may be out of date.";
    await waitFor(() => {
      expect(screen.getByTestId("limits-announcer")).toHaveTextContent(refreshWords);
    });
    // Shown once as a Banner that is not itself a live region (the announcer speaks it).
    expect(screen.getAllByText(refreshWords).filter((el) => el.closest("[role=status],[role=alert]") !== null)).toEqual([]);
    expect(screen.getByRole("table", { name: "Texting" })).toBeInTheDocument();
    expect(within(form()).getByRole("textbox", { name: /New value/ })).toHaveValue("12000");
    expect(await within(form()).findByText("The latest values could not be loaded. What you typed is still here. Try Reload again.")).toBeInTheDocument();
  });

  it("Summary_goes_out_of_date_at_midnight_and_save_sends_what_it_then_says", async () => {
    const clock = { now: new Date("2026-12-31T23:00:00Z") };
    const { fake, user } = await openAt(clock);
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    await user.type(within(form()).getByRole("textbox", { name: /New value/ }), "12000");
    expect(
      within(form()).getByText(
        "Changes the monthly text allowance for Harbor Fictional Motors (whole group) from 10,000 texts to 12,000 texts, starting today, until 1 Jan 2027, when the scheduled change to 15,000 texts starts.",
      ),
    ).toBeInTheDocument();
    clock.now = new Date("2027-01-01T00:05:00Z");
    await fillAndSave(user, {});
    expect(await within(form()).findByText("What will be saved has changed. Check it, then save again.")).toBeInTheDocument();
    const now = "Changes the monthly text allowance for Harbor Fictional Motors (whole group) from 15,000 texts to 12,000 texts, starting today.";
    expect(within(form()).getAllByText(now)).toHaveLength(2);
    expect(fake.writes).toEqual([]);
    const renewal = fake.entitlements().find((e) => e.id === ids.smsAllowanceRenewal);
    await user.click(within(form()).getByRole("button", { name: "Save change" }));
    await (await toasts()).findByText("Monthly text allowance changed to 12,000 texts for the whole group.");
    expect(fake.writes).toEqual([
      {
        kind: "replace",
        entitlementId: ids.smsAllowanceRenewal,
        ifMatch: `"${renewal?.rowVersion ?? ""}"`,
        body: { value: "12000", effectiveFrom: "2027-01-01T00:05:00.000Z", contractRef: "MSA-2027-014", reason: "Renewal signed" },
      },
    ]);
  });

  it("A_period_ending_between_open_and_save_changes_what_will_be_saved", async () => {
    const clock = { now: new Date("2026-12-10T15:00:00Z") };
    const ending = contract().map((e) => (e.id === ids.smsAllowanceNorth ? { ...e, effectiveTo: "2026-12-10T16:00:00Z" } : e));
    const { fake, user } = await openAt(clock, { entitlements: ending });
    await user.click(within(row("Texting", "Monthly text allowance", "Example North Store")).getByRole("button"));
    await user.type(within(form()).getByRole("textbox", { name: /New value/ }), "3000");
    expect(within(form()).getByText(/from 2,500 texts to 3,000 texts, starting today, until 10 Dec 2026\.$/)).toBeInTheDocument();
    clock.now = new Date("2026-12-10T16:30:00Z");
    await fillAndSave(user, {});
    expect(await within(form()).findByText("What will be saved has changed. Check it, then save again.")).toBeInTheDocument();
    expect(within(form()).getAllByText(/\(Example North Store\) from 10,000 texts to 3,000 texts, starting today\.$/)).toHaveLength(2);
    expect(fake.writes).toEqual([]);
  });

  it("A_group_value_replaced_while_a_store_change_is_open_changes_the_from_value", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Phone numbers per store")).getByRole("button"));
    await user.selectOptions(within(form()).getByRole("combobox", { name: /Applies to/ }), "Example South Store");
    await user.type(within(form()).getByRole("textbox", { name: /New value/ }), "2");
    expect(within(form()).getByText(/\(Example South Store\) from 1 to 2, starting today\.$/)).toBeInTheDocument();
    fake.touch(ids.numbers, { value: "4" });
    await fillAndSave(user, {});
    expect(await within(form()).findByText("What will be saved has changed. Check it, then save again.")).toBeInTheDocument();
    expect(within(form()).getAllByText(/\(Example South Store\) from 4 to 2, starting today\.$/)).toHaveLength(2);
    expect(fake.writes).toEqual([]);
  });

  it("The_same_value_as_now_is_said_and_not_sent", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    await fillAndSave(user, { value: "10,000" });
    const same = "This is the same as the current value for Harbor Fictional Motors (whole group): 10,000 texts. Nothing would change.";
    expect(await within(form()).findByRole("alert")).toHaveTextContent(same);
    expect(within(form()).getAllByText(same).length).toBeGreaterThanOrEqual(1);
    expect(fake.writes).toEqual([]);
  });
  it("A_grant_made_by_someone_else_meanwhile_is_caught", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Separate sub-account per store")).getByRole("button"));
    fake.add(entitlement({ id: fakeEntitlementId(70), key: "sms.separateSubaccount", value: "true", effectiveFrom: "2026-12-10T12:00:00Z" }));
    await fillAndSave(user, { select: "Yes" });
    expect(await within(form()).findByText("What will be saved has changed. Check it, then save again.")).toBeInTheDocument();
    expect(
      within(form()).getAllByText("This is the same as the current value for Harbor Fictional Motors (whole group): Yes. Nothing would change."),
    ).toHaveLength(2);
    expect(fake.writes).toEqual([]);

    // A grant racing past the fresh read is refused as an overlap: the same words as a 412, with Reload.
    await user.selectOptions(within(form()).getByRole("combobox", { name: /New value/ }), "No");
    fake.answerWritesWith(() => problemResponse(409, "entitlement-overlap", "The period overlaps another entitlement for this key at this level."));
    await user.click(within(form()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(within(form()).getByRole("alert")).toHaveTextContent("Someone else changed this limit while you were working. Nothing was saved.");
    });
    expect(within(within(form()).getByRole("alert")).getByRole("button", { name: "Reload" })).toBeInTheDocument();
  });
  it("A_cancelled_next_change_is_caught_before_a_grant_ends_at_it", async () => {
    const storeChange = entitlement({
      id: fakeEntitlementId(71),
      key: "sms.numbersPerRooftop",
      value: "3",
      rooftopId: south,
      effectiveFrom: "2027-02-01T00:00:00Z",
    });
    const { fake, user } = await open({ entitlements: [...contract(), storeChange] });
    await user.click(within(row("Texting", "Phone numbers per store")).getByRole("button"));
    await user.selectOptions(within(form()).getByRole("combobox", { name: /Applies to/ }), "Example South Store");
    await user.type(within(form()).getByRole("textbox", { name: /New value/ }), "2");
    expect(
      within(form()).getByText(
        "Changes the phone numbers per store for Harbor Fictional Motors (Example South Store) from 1 to 2, starting today, until 1 Feb 2027, when the scheduled change to 3 starts.",
      ),
    ).toBeInTheDocument();
    // Someone cancels that scheduled change meanwhile: the grant would no longer end there.
    fake.touch(storeChange.id, { effectiveTo: storeChange.effectiveFrom });
    await fillAndSave(user, {});
    expect(await within(form()).findByText("What will be saved has changed. Check it, then save again.")).toBeInTheDocument();
    expect(fake.writes).toEqual([]);
    expect(
      within(form()).getAllByText("Changes the phone numbers per store for Harbor Fictional Motors (Example South Store) from 1 to 2, starting today."),
    ).toHaveLength(2);
  });

  it("Summary_says_exactly_what_will_be_saved_and_follows_the_level", async () => {
    const { user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    const box = form();
    expect(within(box).getByText("Enter the new value and when it starts to see exactly what will be saved.")).toBeInTheDocument();
    expect(within(box).getByText("Now: 10,000 texts for the whole group. 0 means no limit.")).toBeInTheDocument();
    await user.type(within(box).getByRole("textbox", { name: /New value/ }), "15,000");
    expect(
      within(box).getByText(
        "Changes the monthly text allowance for Harbor Fictional Motors (whole group) from 10,000 texts to 15,000 texts, starting today, until 1 Jan 2027, when the scheduled change to 15,000 texts starts.",
      ),
    ).toBeInTheDocument();
    // The "Now:" line and the summary follow the level chosen.
    await user.selectOptions(within(box).getByRole("combobox", { name: /Applies to/ }), "Example North Store");
    expect(within(box).getByText("Now: 2,500 texts for Example North Store. 0 means no limit.")).toBeInTheDocument();
    expect(
      within(box).getByText("Changes the monthly text allowance for Harbor Fictional Motors (Example North Store) from 2,500 texts to 15,000 texts, starting today."),
    ).toBeInTheDocument();
    await user.clear(within(box).getByRole("textbox", { name: /New value/ }));
    await user.type(within(box).getByRole("textbox", { name: /New value/ }), "0");
    expect(within(box).getByText(/0 removes the limit: texts will never stop at an allowance\.$/)).toBeInTheDocument();
    expect(within(box).getByRole("button", { name: "Save change" })).toHaveAccessibleDescription(/0 removes the limit/);
  });

  it("A_change_starting_exactly_when_a_scheduled_change_starts_is_refused_here", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
    const box = form();
    await user.selectOptions(within(box).getByRole("combobox", { name: "Starts" }), "On a later date");
    await user.type(within(box).getByLabelText(/Start date/), "2027-01-01");
    await user.type(within(box).getByRole("textbox", { name: /New value/ }), "20000");
    expect(within(box).getByText(/A scheduled change to this limit already starts on 1 Jan 2027/)).toBeInTheDocument();
    await fillAndSave(user, {});
    expect(await within(box).findByRole("alert")).toHaveTextContent("Cancel it under Scheduled changes first, or choose another date.");
    expect(fake.writes).toEqual([]);
  });

  it("Refusals_and_unconfirmed_saves_keep_the_form_and_never_retry", async () => {
    const { fake, user } = await open();
    await user.click(within(row("Texting", "Third-party lead consent")).getByRole("button"));
    // A refused start goes on Starts when it is "Today" (the date field is not shown).
    fake.answerWritesWith(() =>
      problemResponse(400, "validation-failed", "The request is not valid.", { errors: { effectiveFrom: ["Must be after the start."] } }),
    );
    await fillAndSave(user, { select: "No" });
    const starts = within(form()).getByRole("combobox", { name: "Starts" });
    await waitFor(() => {
      expect(starts).toHaveAccessibleDescription(/The server did not accept this start. Choose today or a later date./);
    });
    expect(starts).toHaveFocus();
    expect(within(form()).getByRole("combobox", { name: /New value/ })).toHaveValue("false");

    fake.answerWritesWith(() => HttpResponse.error());
    await user.click(within(form()).getByRole("button", { name: "Save change" }));
    await waitFor(() => {
      expect(within(form()).getByRole("alert")).toHaveTextContent("We could not confirm whether the change was saved.");
    });
    expect(within(form()).getByRole("alert")).toHaveTextContent("Check the table before you try again.");
    expect(fake.writes).toHaveLength(2);
  });

  it("A_programming_error_before_sending_says_nothing_was_sent", async () => {
    const { fake, user } = await open({
      entitlements: contract().map((e) => (e.id === ids.numbers ? { ...e, rowVersion: '"already-quoted"' } : e)),
    });
    await user.click(within(row("Texting", "Phone numbers per store")).getByRole("button"));
    await fillAndSave(user, { value: "2" });
    const alert = await within(form()).findByRole("alert");
    expect(alert).toHaveTextContent("Something went wrong. Nothing was sent.");
    expect(fake.writes).toEqual([]);
  });

  it("Cancel_conflict_on_a_still_scheduled_change_keeps_the_panel", async () => {
    const { fake, user } = await open();
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Renewal withdrawn");
    // Someone else gives the renewal an end meanwhile: it is still scheduled.
    fake.touch(ids.smsAllowanceRenewal, { effectiveTo: "2027-06-01T00:00:00Z" });
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    const alert = await within(panel).findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this scheduled change while you were working.");
    expect(within(alert).getByRole("button", { name: "Reload" })).toBeInTheDocument();
    expect(within(panel).getByRole("textbox", { name: /Reason/ })).toHaveValue("Renewal withdrawn");
    expect(
      within(panel).getByText(
        "It will not take effect. The current value of 10,000 texts for the whole group will continue after 1 Jan 2027, until 1 Jun 2027.",
      ),
    ).toBeInTheDocument();
    const fresh = fake.entitlements().find((e) => e.id === ids.smsAllowanceRenewal);
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await (await toasts()).findByText(/The scheduled change to monthly text allowance was cancelled\./);
    expect(fake.writes.map((w) => w.ifMatch)).toEqual([expect.stringMatching(/^"/), `"${fresh?.rowVersion ?? ""}"`]);
  });

  it("Cancel_panel_sends_nothing_after_a_change_behind_it_until_reload", async () => {
    const { app, fake, user } = await open();
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Renewal withdrawn");
    // Someone else gives the renewal an end; a background refresh brings it in.
    fake.touch(ids.smsAllowanceRenewal, { effectiveTo: "2027-06-01T00:00:00Z" });
    await app.queryClient.invalidateQueries({ queryKey: ["tenants"] });
    expect(await within(panel).findByText("Reload to see what cancelling it will do now, then confirm. What you typed is kept.")).toBeInTheDocument();
    // The outcome still says what the panel opened with.
    expect(
      within(panel).getByText("It will not take effect. The current value of 10,000 texts for the whole group will continue after 1 Jan 2027."),
    ).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    expect(fake.writes).toEqual([]);
    expect(within(panel).getByRole("textbox", { name: /Reason/ })).toHaveValue("Renewal withdrawn");

    await user.click(within(panel).getByRole("button", { name: "Reload" }));
    expect(
      within(panel).getByText(
        "It will not take effect. The current value of 10,000 texts for the whole group will continue after 1 Jan 2027, until 1 Jun 2027.",
      ),
    ).toBeInTheDocument();
    const fresh = fake.entitlements().find((e) => e.id === ids.smsAllowanceRenewal);
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await (await toasts()).findByText(/The scheduled change to monthly text allowance was cancelled\./);
    expect(fake.writes.map((w) => w.ifMatch)).toEqual([`"${fresh?.rowVersion ?? ""}"`]);
  });

  it("Cancel_panel_notices_when_another_period_changes_what_cancelling_does", async () => {
    const { app, fake, user } = await open();
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Renewal withdrawn");
    // Someone else changes the current allowance (not the scheduled change itself); a background refresh brings it in.
    const renewal = fake.entitlements().find((e) => e.id === ids.smsAllowanceRenewal);
    fake.touch(ids.smsAllowance, { value: "12000" });
    await app.queryClient.invalidateQueries({ queryKey: ["tenants"] });
    expect(
      await within(panel).findByText("Reload to see what cancelling it will do now, then confirm. What you typed is kept."),
    ).toBeInTheDocument();
    expect(within(panel).getByText(/Someone else changed this limit since you opened it/, { selector: "p" })).toBeInTheDocument();
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    expect(fake.writes).toEqual([]);
    expect(within(panel).getByRole("textbox", { name: /Reason/ })).toHaveValue("Renewal withdrawn");

    await user.click(within(panel).getByRole("button", { name: "Reload" }));
    expect(
      within(panel).getByText("It will not take effect. The current value of 12,000 texts for the whole group will continue after 1 Jan 2027."),
    ).toBeInTheDocument();
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await (await toasts()).findByText(/The scheduled change to monthly text allowance was cancelled\./);
    // The scheduled change itself did not change: its version is the one the panel opened with.
    expect(fake.writes.map((w) => w.ifMatch)).toEqual([`"${renewal?.rowVersion ?? ""}"`]);
  });

  it("Cancel_refused_by_the_server_as_started_closes_with_the_section_banner", async () => {
    const server_ = { now: new Date("2026-12-31T23:00:00Z") };
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...fakeDealer(dealer()).handlers);
    const fake = fakeLimits(tenantId, { entitlements: contract(), usage: usageRows(), now: () => server_.now });
    server.use(...fake.handlers);
    const pageNow = new Date("2026-12-31T23:00:00Z");
    renderApp(paths.dealerLimits(tenantId), undefined, {
      routes: withRouteElement(
        withRouteElement(routes, routePatterns.dealer, <DealerLayout today={pageNow} />),
        `${routePatterns.dealer}/limits`,
        <ContractLimitsPage now={() => pageNow} />,
      ),
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Too late");
    // The server's clock has passed the start (the browser's has not): the server answers 400 on entitlementId.
    server_.now = new Date("2027-01-01T00:05:00Z");
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    const words = "That change has already started, so it can no longer be cancelled. Change the limit instead.";
    await waitFor(() => {
      expect(screen.getByTestId("scheduled-announcer")).toHaveTextContent(words);
    });
    expect(screen.queryByRole("region", { name: "Cancel this scheduled change" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Scheduled changes" })).toHaveFocus();
    expect(fake.writes.map((w) => w.kind)).toEqual(["cancel"]);
    // The section Banner is not a second live region.
    expect(screen.getAllByText(words).filter((el) => el.closest("[role=status],[role=alert]") !== null)).toEqual([]);
  });

  it("Cancel_conflict_whose_re_read_fails_keeps_the_panel", async () => {
    const { fake, user } = await open();
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Withdrawn");
    fake.answerWritesWith(() => problemResponse(412, "precondition-failed", "The resource was changed by someone else."));
    fake.answerListWith(() => problemResponse(500, "server-error", "Server error"));
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    expect(await within(panel).findByRole("alert")).toHaveTextContent("We could not check what happened to that change. Reload the page.");
    expect(within(panel).getByRole("textbox", { name: /Reason/ })).toHaveValue("Withdrawn");
  });

  it("Cancel_of_a_change_that_is_no_longer_there_says_so_neutrally", async () => {
    const { fake, user } = await open();
    await user.click(screen.getByRole("button", { name: "Cancel the change to monthly text allowance on 1 Jan 2027" }));
    const panel = screen.getByRole("region", { name: "Cancel this scheduled change" });
    await user.type(within(panel).getByRole("textbox", { name: /Reason/ }), "Withdrawn");
    fake.answerWritesWith(() => problemResponse(404, "not-found", "The tenant or record was not found."));
    fake.answerListWith(() => HttpResponse.json(fake.entitlements().filter((e) => e.id !== ids.smsAllowanceRenewal)));
    await user.click(within(panel).getByRole("button", { name: "Cancel the change" }));
    await waitFor(() => {
      expect(screen.getByTestId("scheduled-announcer")).toHaveTextContent("That change is no longer there.");
    });
  });

  it("Summary_clock_refreshes_on_its_interval_and_on_focus_only_when_the_words_change", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    try {
      const clock = { now: new Date("2026-12-31T23:59:30Z") };
      let commits = 0;
      server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
      server.use(...fakeDealer(dealer()).handlers);
      const fake = fakeLimits(tenantId, { entitlements: contract(), usage: usageRows(), now: () => clock.now });
      server.use(...fake.handlers);
      renderApp(paths.dealerLimits(tenantId), undefined, {
        routes: withRouteElement(
          withRouteElement(routes, routePatterns.dealer, <DealerLayout today={clock.now} />),
          `${routePatterns.dealer}/limits`,
          <Profiler id="limits" onRender={() => (commits += 1)}>
            <ContractLimitsPage now={() => clock.now} />
          </Profiler>,
        ),
      });
      const user = userEvent.setup();
      await screen.findByRole("table", { name: "Texting" });
      await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
      const box = form();
      await user.type(within(box).getByRole("textbox", { name: /New value/ }), "12000");
      const before = /from 10,000 texts to 12,000 texts, starting today, until 1 Jan 2027/;
      expect(within(box).getByText(before)).toBeInTheDocument();

      // Time passes, the words do not change: nothing is re-rendered.
      clock.now = new Date("2026-12-31T23:59:45Z");
      const settled = commits;
      act(() => {
        vi.advanceTimersByTime(15_000);
      });
      act(() => {
        fireEvent.focus(window);
      });
      expect(commits).toBe(settled);

      // A boundary passes: the next tick shows the new sentence.
      clock.now = new Date("2027-01-01T00:00:05Z");
      act(() => {
        vi.advanceTimersByTime(15_000);
      });
      expect(within(box).getByText(/from 15,000 texts to 12,000 texts, starting today\.$/)).toBeInTheDocument();

      // And on focus: back before the boundary (a clock correction), the sentence follows at once.
      clock.now = new Date("2026-12-31T23:59:50Z");
      act(() => {
        fireEvent.focus(window);
      });
      expect(within(box).getByText(before)).toBeInTheDocument();
      expect(fake.writes).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });

  it("A_clock_refresh_during_a_save_waits_until_the_save_settles", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    try {
      const clock = { now: new Date("2026-12-31T23:59:30Z") };
      const { fake, user } = await openAt(clock);
      await user.click(within(row("Texting", "Monthly text allowance")).getByRole("button"));
      const box = form();
      let release: () => void = () => undefined;
      fake.answerWritesWith(async () => {
        await new Promise<void>((resolve) => {
          release = resolve;
        });
        return problemResponse(500, "server-error", "Server error");
      });
      await fillAndSave(user, { value: "12000" });
      // Testing Library's waitFor polls with setInterval, which is faked here; Vitest's own polls on real timers (and moves the faked
      // clock 50 ms per check, far from the form's 15 s refresh).
      await vi.waitFor(
        () => {
          expect(fake.writes).toHaveLength(1);
        },
        { timeout: 2_000 },
      );
      const before = /from 10,000 texts to 12,000 texts, starting today, until 1 Jan 2027/;
      clock.now = new Date("2027-01-01T00:00:05Z");
      act(() => {
        vi.advanceTimersByTime(15_000);
      });
      expect(within(box).getByText(before)).toBeInTheDocument();
      release();
      expect(await within(box).findByText("We could not confirm whether the change was saved.")).toBeInTheDocument();
      await waitFor(() => {
        expect(within(box).getByText(/from 15,000 texts to 12,000 texts, starting today\.$/)).toBeInTheDocument();
      });
    } finally {
      vi.useRealTimers();
    }
  });

  it("Unknown_limit_key_is_shown_under_other", async () => {
    await open({
      entitlements: [
        ...contract(),
        entitlement({ id: fakeEntitlementId(50), key: "sms.futureThing", value: "7" }),
        entitlement({ id: fakeEntitlementId(51), key: "email.laterThing", value: "on", effectiveFrom: "2027-03-01T00:00:00Z" }),
      ],
    });
    const other = row("Other", "sms.futureThing");
    expect(within(other).getByText("7")).toBeInTheDocument();
    expect(within(other).queryByRole("button")).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Other" })).toBeInTheDocument();
    // Only a scheduled period: "Not set" now, and the change listed (not cancellable here).
    const later = row("Other", "email.laterThing");
    expect(within(later).getAllByText("Not set")).toHaveLength(2);
    const item = within(screen.getByRole("list", { name: "Scheduled changes" }))
      .getByText("email.laterThing changes to on for the whole group on 1 Mar 2027.")
      .closest("li") as HTMLElement;
    expect(within(item).queryByRole("button")).not.toBeInTheDocument();
    expect(within(item).getByText("This limit is not known to this console, so the change cannot be cancelled here.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Account_rows_stay_locked_when_connections_cannot_be_read_and_locked_scheduled_changes_cannot_be_cancelled", async () => {
    const accountChange = entitlement({ id: fakeEntitlementId(80), key: "sms.dealerOwnedAccount", value: "true", effectiveFrom: "2027-02-01T00:00:00Z" });
    await open({
      connections: "error",
      entitlements: [...contract().map((e) => (e.id === ids.smsAccount ? { ...e, effectiveTo: "2027-02-01T00:00:00Z" } : e)), accountChange],
    });
    const note = "Could not check this channel's connections, so it cannot be changed here right now.";
    await waitFor(() => {
      expect(within(row("Texting", "Account")).getByText(note)).toBeInTheDocument();
    });
    expect(within(row("Texting", "Account")).queryByRole("button")).not.toBeInTheDocument();
    const item = within(screen.getByRole("list", { name: "Scheduled changes" })).getByText(/^Account changes to/).closest("li") as HTMLElement;
    expect(within(item).getByText(note)).toBeInTheDocument();
    expect(within(item).queryByRole("button")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Closed_dealer_is_read_only", async () => {
    await open({}, dealer({ status: "Closed" }));
    expect(screen.getByText("This dealer is closed, so its contract limits cannot be changed.")).toBeInTheDocument();
    expect(within(row("Texting", "Monthly text allowance")).getByText("10,000 texts")).toBeInTheDocument();
    for (const name of ["Texting", "Email", "At the allowance"]) expect(within(table(name)).queryByRole("button")).not.toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "Scheduled changes" })).queryByRole("button")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Raise the allowance/ })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_failed_read_offers_try_again", async () => {
    let fail = true;
    server.use(
      http.get("/ops/tenants/:tenantId/entitlements", () => (fail ? problemResponse(500, "server-error", "Server error") : undefined)),
    );
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...fakeDealer(dealer()).handlers);
    const fake = fakeLimits(tenantId, { entitlements: contract(), usage: usageRows() });
    server.use(...fake.handlers);
    server.use(
      http.get("/ops/tenants/:tenantId/entitlements", () => (fail ? problemResponse(500, "server-error", "Server error") : undefined)),
    );
    const routeTable = withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={now} />),
      `${routePatterns.dealer}/limits`,
      <ContractLimitsPage now={() => now} />,
    );
    renderApp(paths.dealerLimits(tenantId), undefined, { routes: routeTable });
    const error = await screen.findByRole("alert");
    expect(error).toHaveTextContent("The contract limits could not be loaded.");
    fail = false;
    await userEvent.setup().click(within(error).getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("table", { name: "Texting" })).toBeInTheDocument();
  });
});
