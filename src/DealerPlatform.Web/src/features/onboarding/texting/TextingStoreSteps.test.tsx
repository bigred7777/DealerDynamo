import { screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { describeStepError } from "../onboardingReasons";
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
import { DealerLayout } from "../../dealers/DealerLayout";
import { TextingWizardPage } from "./TextingWizardPage";

const tenantId = fakeTenantId(62);
const north = fakeRooftopId(1);
const south = fakeRooftopId(2);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: south, name: "Example South Store" },
];
const texting = [entitlement({ id: fakeEntitlementId(80), key: "sms.included", value: "true" })];
const managed = () => connection("Sms", { config: { subaccountSid: "test-subaccount-1" } });
const brandDone = (rooftopId: string | null = null): StepRowFixture[] =>
  ["business-profile", "brand", "campaign", "messaging-service", "carrier-optout"].map((step) => ({
    track: "SmsBrand",
    rooftopId,
    step,
    status: "Done",
    providerRef: `test-${step}`,
  }));

async function open(options: Partial<FakeOnboardingOptions> = {}, view: { brand?: string; store?: string; step?: string } = {}, dealer: Partial<TenantDetail> = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeLimits(tenantId).handlers);
  server.use(
    ...fakeDealer(
      tenantDetail({ id: tenantId, name: "Aspen Fictional Motors", rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })), ...dealer }),
    ).handlers,
  );
  const fake = fakeOnboarding(tenantId, { rooftops, entitlements: texting, profiles: [null], connections: [managed()], rows: brandDone(), ...options });
  server.use(...fake.handlers);
  const app = renderApp(paths.dealerTexting(tenantId, view), undefined, {
    routes: withRouteElement(
      withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
      `${routePatterns.dealer}/texting`,
      <TextingWizardPage now={() => fakeServerNow} />,
    ),
  });
  await screen.findByRole("navigation", { name: "Texting setup steps" });
  return { app, fake, user: userEvent.setup() };
}

/** The address's wizard parameters, whatever their order. */
const view = (location: string) => Object.fromEntries(new URL(location, "http://localhost").searchParams);
const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const railButton = (name: RegExp) => within(screen.getByRole("navigation", { name: "Texting setup steps" })).getByRole("button", { name });
const posts = (fake: { requests: OnboardingRequest[] }, path: string) => fake.requests.filter((r) => r.method !== "GET" && r.path === path);
async function confirm(user: UserEvent, title: string | RegExp, button: string) {
  const dialog = await screen.findByRole("dialog", { name: title });
  await user.click(within(dialog).getByRole("button", { name: button }));
  return dialog;
}

describe("Texting wizard: store steps and store brands", () => {
  it("Phone_number_is_bought_after_a_confirmation_and_shown", async () => {
    const { fake, user } = await open({}, { store: north, step: "number" });
    expect(screen.getByRole("list", { name: /^Store: Example North Store/ })).toBeInTheDocument();
    const box = panel();
    await user.type(within(box).getByRole("textbox", { name: /Area code/ }), "123");
    await user.click(within(box).getByRole("button", { name: "Buy a phone number" }));
    expect(await within(box).findByText("Enter three digits, the first from 2 to 9, or leave it empty.")).toBeInTheDocument();
    await user.clear(within(box).getByRole("textbox", { name: /Area code/ }));
    await user.type(within(box).getByRole("textbox", { name: /Area code/ }), "555");
    // No number in that area code: said in plain words, nothing more bought.
    fake.answerWith("sms/number", () => problemResponse(422, "provisioning-failed", "The provider refused the request.", { reasonCode: "no-numbers-available" }));
    await user.click(within(box).getByRole("button", { name: "Buy a phone number" }));
    const dialog = await confirm(user, "Buy a phone number for Example North Store?", "Buy the number");
    expect(within(dialog).getByText("Twilio charges for this every month. The number cannot be released here.")).toBeInTheDocument();
    // Said by the outcome and by the step's recorded status.
    expect((await within(panel()).findAllByText("Twilio has no phone number available in that area code right now.")).length).toBeGreaterThan(0);
    fake.answerWith("sms/number", undefined);
    await user.click(within(panel()).getByRole("button", { name: "Buy a phone number" }));
    await confirm(user, /Buy a phone number/, "Buy the number");
    expect(await within(panel()).findByText("A number was bought for Example North Store: (555) 010-0001.")).toBeInTheDocument();
    expect(posts(fake, "sms/number").at(-1)?.body).toEqual({ rooftopId: north, areaCode: "555" });
    await waitFor(() => {
      expect(railButton(/^8\. Phone number, Done$/)).toBeInTheDocument();
    });
    expect(within(panel()).getByText("A number has been bought for Example North Store (Twilio's id for it ends in 0001).")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Buy a phone number" })).not.toBeInTheDocument();
    // On the group's registration there is no further number to buy here.
    expect(within(panel()).queryByRole("button", { name: "Buy this store's own number" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("A_store_on_its_own_registration_can_buy_its_own_number_once_confirmed", async () => {
    const rows: StepRowFixture[] = [
      ...brandDone(),
      ...brandDone(north).filter((r) => r.step !== "carrier-optout"),
      { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done", providerRef: "test-number-0007" },
    ];
    const connections = [managed(), connection("Sms", { id: "00000000-0000-4000-8000-0000000c0099", rooftopId: north, config: { subaccountSid: "test-subaccount-2" } })];
    const limit = entitlement({ id: fakeEntitlementId(82), key: "sms.numbersPerRooftop", value: "2" });
    const { fake, user } = await open({ rows, profiles: [null, north], connections, entitlements: [...texting, limit] }, { store: north, step: "number" });
    expect(within(panel()).getByText("A number has been bought for Example North Store (Twilio's id for it ends in 0007).")).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Buy this store's own number" }));
    const dialog = await confirm(user, "Buy an additional number for Example North Store?", "Buy the additional number");
    expect(within(dialog).getByText(/This buys an additional local number/)).toBeInTheDocument();
    expect(within(dialog).getByText(/Do this only once, after the store moved to its own registration: the console cannot tell whether that number was already bought/)).toBeInTheDocument();
    // The success says it is done once (Task 16): the console cannot tell later whether it was bought.
    expect(await within(panel()).findByText(/^A number was bought for Example North Store: \(555\) \d{3}-\d{4}\. Do not buy it again\.$/)).toBeInTheDocument();
    expect(posts(fake, "sms/number").map((r) => r.body)).toEqual([{ rooftopId: north }]);
    expect(fake.numbersOf(north)).toBe(2);
    // A third number is over the store's limit: said, and pointed to Contract limits.
    await user.click(within(panel()).getByRole("button", { name: "Buy this store's own number" }));
    await confirm(user, "Buy an additional number for Example North Store?", "Buy the additional number");
    expect(await within(panel()).findByRole("link", { name: "Raise the store's number limit in Contract limits" })).toHaveAttribute("href", paths.dealerLimits(tenantId));
    expect(fake.numbersOf(north)).toBe(2);
  });

  it("A_number_is_bought_only_once_while_the_purchase_runs", async () => {
    const { fake, user } = await open({}, { store: north, step: "number" });
    const release = fake.holdActions();
    await user.click(within(panel()).getByRole("button", { name: "Buy a phone number" }));
    await confirm(user, "Buy a phone number for Example North Store?", "Buy the number");
    await waitFor(() => {
      expect(posts(fake, "sms/number")).toHaveLength(1);
    });
    // While it runs there is no way to start a second purchase.
    for (const button of within(panel()).queryAllByRole("button", { name: /Buy/ })) expect(button).toBeDisabled();
    release();
    expect(await within(panel()).findByText(/^A number was bought for Example North Store/)).toBeInTheDocument();
    expect(posts(fake, "sms/number")).toHaveLength(1);
  });

  it("Test_text_goes_to_a_real_phone_after_a_confirmation_every_time", async () => {
    const { app, fake, user } = await open(
      { rows: [...brandDone(), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }], optedInNumbers: ["+15550100002"] },
      { store: north, step: "test-send" },
    );
    const box = panel();
    expect(within(box).getByText(/The test goes to a real phone\. The number must belong to a customer of this dealer who has agreed to receive texts/)).toBeInTheDocument();
    expect(within(box).getByText(/not sent during the store's quiet hours/)).toBeInTheDocument();
    await user.type(within(box).getByRole("textbox", { name: /Phone number to text/ }), "(555) 010-0002");
    await user.click(within(box).getByRole("button", { name: "Send a test text" }));
    const dialog = await screen.findByRole("dialog", { name: "Send a test text to (555) 010-0002?" });
    expect(within(dialog).getByText("This is a test message from Example North Store to confirm texting is set up. No reply is needed.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog).getByRole("button", { name: "Send the test text" }));
    expect(await within(panel()).findByText("The test text is on its way. This step is done when it is reported delivered.")).toBeInTheDocument();
    expect(posts(fake, "sms/test-send").map((r) => r.body)).toEqual([{ rooftopId: north, to: "(555) 010-0002" }]);
    // The number typed is never in the address.
    expect(app.location()).not.toContain("0100002");
    // Delivered: "Send another test text", confirmed again, sent without the "already under way" check.
    fake.setStep({ track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    await waitFor(() => {
      expect(railButton(/^9\. Test text, Done$/)).toBeInTheDocument();
    });
    const to = await within(panel()).findByRole("textbox", { name: /Phone number to text/ });
    await user.clear(to);
    await user.type(to, "+15550100002");
    await user.click(within(panel()).getByRole("button", { name: "Send another test text" }));
    const again = await confirm(user, "Send a test text to (555) 010-0002?", "Send the test text");
    // Not live yet: the step waits again and Go live is blocked until the text is delivered.
    expect(within(again).getByText(/This step goes back to waiting until the new text is delivered, and Example North Store cannot be put live until then\./)).toBeInTheDocument();
    await waitFor(() => {
      expect(posts(fake, "sms/test-send")).toHaveLength(2);
    });
    await waitFor(() => {
      expect(railButton(/^9\. Test text, Waiting$/)).toBeInTheDocument();
    });
    // While it is being delivered the form is not shown, and that is said (final review O-m7).
    expect(within(panel()).getByText(/The last test text is still being delivered/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("textbox", { name: /Phone number to text/ })).not.toBeInTheDocument();
    // Delivered: the form is back, and the number typed was cleared once the text went out.
    fake.setStep({ track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    expect(await within(panel()).findByRole("textbox", { name: /Phone number to text/ })).toHaveValue("");
  });

  it("A_test_text_already_under_way_keeps_the_number_typed", async () => {
    // Final review O-m4: nothing was sent, so the number stays in the field.
    const { fake, user } = await open(
      { rows: [...brandDone(), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }], optedInNumbers: ["+15550100002"] },
      { store: north, step: "test-send" },
    );
    await user.type(within(panel()).getByRole("textbox", { name: /Phone number to text/ }), "+15550100002");
    await user.click(within(panel()).getByRole("button", { name: "Send a test text" }));
    // Someone else sent one meanwhile.
    fake.setStep({ track: "SmsRooftop", rooftopId: north, step: "test-send", status: "WaitingOnProvider" });
    await confirm(user, /Send a test text/, "Send the test text");
    expect(await within(panel()).findByText("This was already under way, so nothing new was started.")).toBeInTheDocument();
    expect(posts(fake, "sms/test-send")).toEqual([]);
    fake.setStep({ track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    expect(await within(panel()).findByRole("textbox", { name: /Phone number to text/ })).toHaveValue("+15550100002");
  });

  it("Another_test_text_on_a_live_store_says_it_stays_live", async () => {
    const rows: StepRowFixture[] = [
      ...brandDone(),
      { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" },
      { track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" },
      { track: "SmsRooftop", rooftopId: north, step: "live", status: "Done" },
    ];
    const { fake, user } = await open({ rows, optedInNumbers: ["+15550100002"] }, { store: north, step: "test-send" });
    await user.type(within(panel()).getByRole("textbox", { name: /Phone number to text/ }), "+15550100002");
    await user.click(within(panel()).getByRole("button", { name: "Send another test text" }));
    const dialog = await confirm(user, "Send a test text to (555) 010-0002?", "Send the test text");
    expect(within(dialog).getByText(/Example North Store stays live; the result shows on this step\./)).toBeInTheDocument();
    expect(within(dialog).queryByText(/goes back to waiting/)).not.toBeInTheDocument();
    await waitFor(() => {
      expect(posts(fake, "sms/test-send")).toHaveLength(1);
    });
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(railButton(/^9\. Test text, Done$/)).toBeInTheDocument();
  });

  it("Test_text_refusals_are_said_on_the_step", async () => {
    const { fake, user } = await open(
      { rows: [...brandDone(), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }], optedInNumbers: [], numbersWithoutConsent: ["+15550100004"] },
      { store: north, step: "test-send" },
    );
    await user.type(within(panel()).getByRole("textbox", { name: /Phone number to text/ }), "+15550100003");
    await user.click(within(panel()).getByRole("button", { name: "Send a test text" }));
    await confirm(user, /Send a test text/, "Send the test text");
    expect(await within(panel()).findByText(describeStepError("test-send-no-customer").title)).toBeInTheDocument();
    expect(within(panel()).getByText(describeStepError("test-send-no-customer").remedy)).toBeInTheDocument();
    const to = within(panel()).getByRole("textbox", { name: /Phone number to text/ });
    await user.clear(to);
    await user.type(to, "+15550100004");
    await user.click(within(panel()).getByRole("button", { name: "Send a test text" }));
    await confirm(user, /Send a test text/, "Send the test text");
    expect(await within(panel()).findByText(describeStepError("sms-no-optin").title)).toBeInTheDocument();
    expect(posts(fake, "sms/test-send")).toHaveLength(2);
    expect(within(panel()).queryByText("The test text is on its way. This step is done when it is reported delivered.")).not.toBeInTheDocument();
    expect(within(panel()).getByRole("textbox", { name: /Phone number to text/ })).toHaveValue("+15550100004");
  });

  it("Test_text_explains_tenant_inactive_for_a_suspended_dealer", async () => {
    const { fake } = await open(
      { rows: [...brandDone(), { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" }] },
      { store: north, step: "test-send" },
      { status: "Suspended" },
    );
    const box = panel();
    // Final review O-m5: nothing was attempted, so "would not be sent".
    expect(within(box).getByText("The dealer is Suspended, so a test text would not be sent. It can be sent once the dealer is reactivated.")).toBeInTheDocument();
    expect(within(box).queryByRole("button", { name: /test text/ })).not.toBeInTheDocument();
    expect(within(box).queryByRole("textbox")).not.toBeInTheDocument();
    expect(posts(fake, "sms/test-send")).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Go_live_says_what_it_means_and_a_live_store_can_be_taken_out", async () => {
    const rows: StepRowFixture[] = [
      ...brandDone(),
      { track: "SmsRooftop", rooftopId: north, step: "number", status: "Done" },
      { track: "SmsRooftop", rooftopId: north, step: "test-send", status: "Done" },
    ];
    const { fake, user } = await open({ rows }, { store: north, step: "live" });
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    const dialog = await screen.findByRole("dialog", { name: "Put Example North Store live for texting?" });
    expect(within(dialog).getByText(/From now on Example North Store sends texts/)).toBeInTheDocument();
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "The test text arrived");
    await user.click(within(dialog).getByRole("button", { name: "Put live" }));
    await waitFor(() => {
      expect(railButton(/^10\. Go live, Done$/)).toBeInTheDocument();
    });
    expect(within(panel()).getByText("Example North Store is live for texting.")).toBeInTheDocument();
    // Out of live: a reason and a confirmation that says what stops.
    await user.click(within(panel()).getByRole("button", { name: "Take this store out of live" }));
    const out = await screen.findByRole("dialog", { name: "Take Example North Store out of live?" });
    expect(within(out).getByText(/stops sending texts at once\. Single texts that fall due while it is out of live are not sent, not even later\./)).toBeInTheDocument();
    expect(
      within(out).getByText(
        /A campaign that is sending pauses, and carries on if the store is put live again within 24 hours; after that its remaining customers are skipped\./,
      ),
    ).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(within(out).getByRole("textbox", { name: /Reason/ }), "Dealer asked to pause texting");
    await user.click(within(out).getByRole("button", { name: "Take out of live" }));
    await waitFor(() => {
      expect(railButton(/^10\. Go live, Needs attention$/)).toBeInTheDocument();
    });
    expect(within(panel()).getByText(/staff took it out of live/)).toBeInTheDocument();
    expect(posts(fake, "sms-rooftop/live").map((r) => r.body)).toEqual([
      { rooftopId: north, status: "Done", reason: "The test text arrived" },
      { rooftopId: north, status: "ActionRequired", reason: "Dealer asked to pause texting" },
    ]);
  });

  it("Store_with_its_own_brand_gets_a_unit_switcher", async () => {
    const { app, fake, user } = await open({ profiles: [null, north] });
    const brandSelect = screen.getByRole("combobox", { name: /Brand registration/ });
    expect(within(brandSelect).getByRole("option", { name: "Example North Store (registered separately)" })).toBeInTheDocument();
    await user.selectOptions(brandSelect, north);
    await waitFor(() => {
      expect(app.location()).toContain(`brand=${north}`);
    });
    expect(screen.getByRole("list", { name: "Brand: Example North Store (registered separately)" })).toBeInTheDocument();
    // Its Twilio account step says the store stops texting through the group.
    await user.click(railButton(/^2\. Twilio account/));
    await user.click(await within(panel()).findByRole("button", { name: "Create the Twilio account" }));
    const account = await screen.findByRole("dialog", { name: "Create a Twilio account for Example North Store?" });
    expect(within(account).getByText(/From now on Example North Store stops texting through the group/)).toBeInTheDocument();
    await user.click(within(account).getByRole("button", { name: "Cancel" }));

    // Undo the store's registration while nothing exists at Twilio for it.
    await user.click(screen.getByRole("button", { name: "Stop registering Example North Store separately" }));
    const revert = await screen.findByRole("dialog", { name: "Stop registering Example North Store separately?" });
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(within(revert).getByRole("textbox", { name: /Reason/ }), "Registered in error");
    const version = fake.overview().tracks[0]?.units.find((u) => u.rooftopId === north)?.steps[0]?.rowVersion;
    await user.click(within(revert).getByRole("button", { name: "Stop registering separately" }));
    await waitFor(() => {
      expect(app.location()).not.toContain("brand=");
    });
    // The button that opened the dialog is gone: focus is on the Brand registration selector.
    await waitFor(() => {
      expect(screen.getByRole("combobox", { name: /Brand registration/ })).toHaveFocus();
    });
    const write = posts(fake, "revert").at(-1);
    expect(write?.body).toEqual({ reason: "Registered in error" });
    expect(write?.ifMatch).toBe(`"${version ?? ""}"`);
    await waitFor(() => {
      expect(within(screen.getByRole("combobox", { name: /Brand registration/ })).queryByRole("option", { name: /North Store/ })).not.toBeInTheDocument();
    });

    // Register another store under its own tax ID: its business details open.
    await user.click(screen.getByRole("button", { name: "Register a store under its own tax ID" }));
    const register = await screen.findByRole("dialog", { name: "Register a store under its own tax ID?" });
    await user.selectOptions(within(register).getByRole("combobox", { name: "Store" }), south);
    expect(within(register).getByText(/keeps texting through the group until it has its own Twilio account/)).toBeInTheDocument();
    await user.click(within(register).getByRole("button", { name: "Register separately" }));
    await waitFor(() => {
      expect(view(app.location())).toEqual({ brand: south, step: "business-details" });
    });
    expect(await screen.findByRole("heading", { level: 3, name: "Step 1: Business details" })).toBeInTheDocument();
    expect(within(panel()).getByRole("form", { name: "Business details of Example South Store" })).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByRole("combobox", { name: /Brand registration/ })).toHaveFocus();
    });
    expect(screen.getByRole("combobox", { name: /Brand registration/ })).toHaveValue(south);
  });

  it("Revert_is_not_offered_once_the_store_has_a_Twilio_account", async () => {
    await open({ profiles: [null, north], connections: [managed(), connection("Sms", { id: "00000000-0000-4000-8000-0000000c0099", rooftopId: north })] }, { brand: north });
    // The store's own registration is the one shown, and it offers no revert.
    expect(screen.getByRole("list", { name: "Brand: Example North Store (registered separately)" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Stop registering/ })).not.toBeInTheDocument();
  });

  it("Revert_is_not_offered_while_a_step_has_an_unknown_outcome_at_Twilio", async () => {
    const rows: StepRowFixture[] = [
      ...brandDone(),
      { track: "SmsBrand", rooftopId: north, step: "business-profile", status: "InProgress", lastError: "provider-outcome-unknown" },
    ];
    await open({ rows, profiles: [null, north] }, { brand: north });
    expect(screen.getByRole("list", { name: "Brand: Example North Store (registered separately)" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Stop registering/ })).not.toBeInTheDocument();
  });

  it("Revert_refusals_are_said_and_the_reason_stays", async () => {
    const { fake, user } = await open({ profiles: [null, north] }, { brand: north });
    const answers: [() => Response, RegExp][] = [
      [() => problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "provisioning-busy" }), /^Another setup step for this dealer is running right now\./],
      [() => problemResponse(412, "precondition-failed", "The resource was changed by someone else."), /^Someone changed the store's registration after you opened this window/],
      [() => problemResponse(428, "precondition-required", "This update needs an If-Match header."), /^Someone changed the store's registration after you opened this window/],
    ];
    await user.click(screen.getByRole("button", { name: "Stop registering Example North Store separately" }));
    const dialog = await screen.findByRole("dialog", { name: "Stop registering Example North Store separately?" });
    await user.type(within(dialog).getByRole("textbox", { name: /Reason/ }), "Registered in error");
    for (const [answer, words] of answers) {
      fake.answerWith("revert", answer);
      await user.click(within(dialog).getByRole("button", { name: "Stop registering separately" }));
      expect(await within(dialog).findByText(words)).toBeInTheDocument();
      expect(within(dialog).getByRole("textbox", { name: /Reason/ })).toHaveValue("Registered in error");
    }
    expect(posts(fake, "revert")).toHaveLength(3);
    // Nothing was undone: the dialog stays open, and the store's own registration is still the one shown behind it.
    expect(screen.getByRole("dialog", { name: "Stop registering Example North Store separately?" })).toBeInTheDocument();
    expect(screen.getByRole("list", { name: "Brand: Example North Store (registered separately)", hidden: true })).toBeInTheDocument();
  });

  it("An_address_naming_a_store_without_its_own_registration_or_an_unknown_store_shows_the_group_and_the_first_store", async () => {
    await open({}, { brand: south, store: "00000000-0000-4000-8000-000000000999" });
    expect(screen.getByRole("list", { name: "Brand: Aspen Fictional Motors (whole group)" })).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: /Brand registration/ })).toHaveValue("");
    expect(within(screen.getByRole("combobox", { name: /Brand registration/ })).queryByRole("option", { name: /South Store/ })).not.toBeInTheDocument();
    expect(screen.getByRole("list", { name: /^Store: Example North Store/ })).toBeInTheDocument();
  });

  it("Store_options_name_the_registration_each_store_texts_under", async () => {
    await open({ rows: [...brandDone(), ...brandDone(north)], profiles: [null, north] });
    const storeSelect = screen.getByRole("combobox", { name: /^Store/ });
    expect(within(storeSelect).getByRole("option", { name: "Example North Store (texts under its own registration)" })).toBeInTheDocument();
    expect(within(storeSelect).getByRole("option", { name: "Example South Store (texts under the group's registration)" })).toBeInTheDocument();
  });

  it("Go_to_opens_the_step_the_server_names_as_blocking", async () => {
    const { fake, user } = await open({}, { store: north, step: "number" });
    fake.answerWith("sms/number", () =>
      problemResponse(409, "onboarding-out-of-order", "An earlier onboarding step is not done.", { blockingStep: "messaging-service", reasonCode: "out-of-order" }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Buy a phone number" }));
    await confirm(user, "Buy a phone number for Example North Store?", "Buy the number");
    await user.click(await within(panel()).findByRole("button", { name: "Go to Messaging service" }));
    expect(await screen.findByRole("heading", { level: 3, name: "Step 6: Messaging service" })).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Step 6: Messaging service" })).toHaveFocus();
    });
  });

  it("A_stores_steps_say_when_texting_is_not_in_its_contract", async () => {
    await open({ entitlements: [entitlement({ id: fakeEntitlementId(81), key: "sms.included", value: "true", rooftopId: south })] }, { store: north, step: "number" });
    expect(within(panel()).getByText("Texting is not in Example North Store's contract. Add it in Contract limits first.")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Buy a phone number" })).not.toBeInTheDocument();
  });

  it("Changing_the_store_keeps_the_brand_and_step_in_the_address", async () => {
    const { app, user } = await open({}, { step: "number" });
    await user.selectOptions(screen.getByRole("combobox", { name: /^Store/ }), south);
    await waitFor(() => {
      expect(view(app.location())).toEqual({ store: south, step: "number" });
    });
    expect(screen.getByRole("list", { name: /^Store: Example South Store/ })).toBeInTheDocument();
  });
});
