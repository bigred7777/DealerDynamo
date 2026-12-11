import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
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
import { onboardingKey } from "../useOnboarding";
import { EmailWizardPage } from "./EmailWizardPage";

// Managed email and the dealer's own domains (Task 15). Every domain, address and value here is made up.
const tenantId = fakeTenantId(64);
const north = fakeRooftopId(1);
const south = fakeRooftopId(2);
const rooftops = [
  { id: north, name: "Example North Store" },
  { id: south, name: "Example South Store" },
];
const customer = "someone@example.com";
const contract = [entitlement({ id: fakeEntitlementId(80), key: "email.included", value: "true" })];
const platformEmail = connection("Email", { config: { subuser: "dd-example", region: "Global" } });
const accountDone: StepRowFixture[] = [
  { track: "EmailGroup", step: "subuser", status: "Done" },
  { track: "EmailGroup", step: "subdomain", status: "Done" },
];
const domain = "cedar-north.example.com";
const requested = (rooftopId: string | null = north, name = domain): StepRowFixture[] => [
  { track: rooftopId === null ? "EmailGroupDomain" : "EmailRooftopDomain", rooftopId, step: "domain-requested", status: "Done", providerRef: name },
];

async function open(options: Partial<FakeOnboardingOptions> = {}, { step, store, dealer = {} }: { step?: string; store?: string; dealer?: Partial<TenantDetail> } = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...fakeLimits(tenantId).handlers);
  server.use(
    ...fakeDealer(
      tenantDetail({ id: tenantId, name: "Cedar Fictional Motors", rooftops: rooftops.map((r) => ({ ...r, timeZone: "Eastern Standard Time" })), ...dealer }),
    ).handlers,
  );
  const fake = fakeOnboarding(tenantId, { rooftops, entitlements: contract, connections: [platformEmail], emailCustomers: [customer], ...options });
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
  if ((options.entitlements ?? contract).length > 0) await screen.findByRole("region", { name: /^Step \d+:/ });
  return { app, fake, user: userEvent.setup() };
}

const rail = () => screen.getByRole("navigation", { name: "Email setup steps" });
const panel = () => screen.getByRole("region", { name: /^Step \d+:/ });
const writes = (fake: { requests: OnboardingRequest[] }, path: string) => fake.requests.filter((r) => r.method !== "GET" && r.path === path);
const reads = (fake: { requests: OnboardingRequest[] }, path: string) => fake.requests.filter((r) => r.method === "GET" && r.path === path);
const dialog = () => screen.getByRole("dialog");

afterEach(() => {
  vi.restoreAllMocks();
});

describe("Email onboarding, managed and own domain", () => {
  it("Managed_email_steps_in_order", async () => {
    const { fake, user } = await open({ connections: [], subdomainWaits: true });
    await screen.findByRole("navigation", { name: "Email setup steps" });
    expect(await screen.findByRole("heading", { level: 3, name: "Step 1: SendGrid account" })).toBeInTheDocument();
    expect(within(rail()).getAllByRole("button").map((b) => b.textContent)).toEqual([
      expect.stringContaining("SendGrid account"),
      expect.stringContaining("Sending domain"),
      expect.stringContaining("Test email"),
      expect.stringContaining("Go live"),
      expect.stringContaining("Request the dealer's domain"),
      expect.stringContaining("Verify the dealer's domain"),
      expect.stringContaining("Dealer's domain in use"),
    ]);
    expect(within(rail()).getByText(/Own domain \(optional\)/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // SendGrid account: confirmed, run once.
    await user.click(within(panel()).getByRole("button", { name: "Set up the SendGrid account" }));
    expect(within(dialog()).getByText(/a key that can only send email/)).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Set up the account" }));
    expect(await within(panel()).findByText("The SendGrid account is set up.")).toBeInTheDocument();
    expect(writes(fake, "email/subuser")).toHaveLength(1);

    // Sending domain, then Test email and Go live are not available until the steps before are done.
    await user.click(within(panel()).getByRole("button", { name: /Next: Sending domain/ }));
    await user.click(await within(panel()).findByRole("button", { name: "Set up the sending domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Set up the domain" }));
    expect(await within(panel()).findByText(/The domain's records are spreading across the internet/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /Set up the sending domain|Run again/ })).not.toBeInTheDocument();
    await user.click(within(rail()).getByRole("button", { name: /Go live/ }));
    expect(await within(panel()).findByText('Finish "Sending domain" first.')).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Mark as done" })).not.toBeInTheDocument();
  });

  it("Sending_domain_waits_with_a_re_read_only_and_runs_again_with_both_effects_named", async () => {
    const { fake, user } = await open({ rows: [accountDone[0] as StepRowFixture, { track: "EmailGroup", step: "subdomain", status: "WaitingOnProvider" }] }, { step: "subdomain" });
    expect(await within(panel()).findByText(/We ask SendGrid for the result every 15 minutes/)).toBeInTheDocument();
    const before = fake.reads();
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    await waitFor(() => {
      expect(fake.reads()).toBeGreaterThan(before);
    });
    expect(writes(fake, "email/subdomain")).toHaveLength(0);

    fake.setStep({ track: "EmailGroup", step: "subdomain", status: "Done" });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    await user.click(await within(panel()).findByRole("button", { name: "Run again" }));
    expect(within(dialog()).getByText(/SendGrid gets a new webhook address/)).toBeInTheDocument();
    expect(within(dialog()).getByText(/the domain's DNS records are\s+written again/)).toBeInTheDocument();
    expect(within(dialog()).getByText("Stores added since the domain was set up get their From address now.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Run again" }));
    expect(await within(panel()).findByText("The sending domain was set up again.")).toBeInTheDocument();
    expect(writes(fake, "email/subdomain")).toHaveLength(1);
  });

  it("Own_domain_shows_dns_records_with_copy_and_states", async () => {
    const { fake, user } = await open({ rows: accountDone }, { store: north, step: "store-domain-requested" });
    await user.type(await within(panel()).findByRole("textbox", { name: /^Domain/ }), "Cedar-North.Example.com");
    await user.click(within(panel()).getByRole("button", { name: "Request the domain" }));
    expect(within(dialog()).getByText(/Nothing is published or changed in\s+the dealer's DNS by this step/)).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Set up the domain" }));
    const table = await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    expect(writes(fake, "email/own-domain")[0]?.body).toEqual({ rooftopId: north, domain: "Cedar-North.Example.com" });
    // The answer's records: no second read.
    expect(reads(fake, "email/own-domain")).toHaveLength(0);
    expect(within(table).getAllByRole("columnheader").map((h) => h.textContent)).toEqual(["Type", "Host", "Value", "State"]);
    const records = fake.recordsOf(domain);
    for (const r of records) {
      const row = within(table).getByRole("row", { name: new RegExp(r.host.replace(/\./g, "\\.")) });
      expect(within(row).getByText("CNAME")).toBeInTheDocument();
      expect(within(row).getByText("Not found yet")).toBeInTheDocument();
      expect(within(row).getByRole("button", { name: `Copy the host ${r.host}` })).toBeInTheDocument();
      expect(within(row).getByRole("button", { name: `Copy the value for ${r.host}` })).toBeInTheDocument();
    }
    expect(await axe(document.body)).toHaveNoViolations();
    // Copy puts the text on the clipboard and says so.
    const first = records[0];
    await user.click(within(table).getByRole("button", { name: `Copy the value for ${first?.host ?? ""}` }));
    expect(await navigator.clipboard.readText()).toBe(first?.data);
    expect(await screen.findByText(`Copied the value for ${first?.host ?? ""}.`)).toBeInTheDocument();
    // A published record reads Found after the records are shown again.
    fake.publishRecords(domain, [first?.host ?? ""]);
    await user.click(within(panel()).getByRole("button", { name: "Show the records again" }));
    await waitFor(() => {
      expect(within(within(table).getByRole("row", { name: new RegExp((first?.host ?? "").replace(/\./g, "\\.")) })).getByText("Found")).toBeInTheDocument();
    });
    expect(reads(fake, "email/own-domain")).toHaveLength(1);
  });

  it("Dmarc_row_states_the_minimum_and_its_state_from_the_check", async () => {
    const { fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    const table = await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    const dmarcRow = within(table).getByRole("row", { name: new RegExp(`_dmarc\\.${domain.replace(/\./g, "\\.")}`) });
    expect(within(dmarcRow).getByText("TXT")).toBeInTheDocument();
    expect(within(dmarcRow).getByText("v=DMARC1; p=none")).toBeInTheDocument();
    expect(within(dmarcRow).getByText("Checked once the records above are found")).toBeInTheDocument();
    expect(within(panel()).getByText(/is the minimum DealerDynamo accepts/)).toBeInTheDocument();
    expect(within(panel()).getByText(/There must be exactly one DMARC record, on this exact domain/)).toBeInTheDocument();
    expect(within(panel()).getByText(/A stricter policy the dealer already has/)).toBeInTheDocument();
    // The records are found but there is no DMARC record: the check says so, and the row too.
    fake.publishRecords(domain);
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect((await within(panel()).findAllByText("The DNS records were found, but the domain has no usable DMARC record.")).length).toBeGreaterThan(0);
    await waitFor(() => {
      const row = within(within(panel()).getByRole("table", { name: `DNS records for ${domain}` })).getByRole("row", { name: /_dmarc\./ });
      expect(within(row).getByText("Not found")).toBeInTheDocument();
    });
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Verify_waits_and_checks_now", async () => {
    // Not a waiting step at the server: a refused check leaves its reason; nothing checks again by itself; "Check now" runs the check.
    const { fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    expect(within(panel()).getByText(/DealerDynamo does not check again by itself/)).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect((await within(panel()).findAllByText("SendGrid did not find all the DNS records yet.")).length).toBeGreaterThan(0);
    expect(within(panel()).getByRole("heading", { level: 3, name: /Verify the store's domain/ })).toBeInTheDocument();
    // No polling for it: the status is not "waiting", so no "Refresh now".
    expect(within(panel()).queryByRole("button", { name: "Refresh now" })).not.toBeInTheDocument();

    // Check now: no confirmation again; one check at a time.
    fake.publishRecords(domain);
    fake.publishDmarc(domain);
    const release = fake.holdActions();
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    await waitFor(() => {
      expect(within(panel()).getByRole("button", { name: "Check now" })).toHaveAttribute("aria-disabled", "true");
    });
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    release();
    expect(await within(panel()).findByText(/The domain is verified and in use for Example North Store/)).toBeInTheDocument();
    expect(writes(fake, "email/own-domain/verify")).toHaveLength(2);
    expect(within(panel()).queryByRole("button", { name: "Check now" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Records_are_read_once_after_each_check", async () => {
    const { app, fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    const recordReads = () => reads(fake, "email/own-domain").length;
    // A background re-read of the onboarding (as polling or a refocus does) must not read the records again.
    const backgroundRead = async () => {
      const before = fake.reads();
      await app.queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
      await vi.waitFor(() => {
        expect(fake.reads()).toBeGreaterThan(before);
      });
    };
    await vi.waitFor(() => {
      expect(recordReads()).toBe(1);
    });
    // A refused first check: one more read.
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    await vi.waitFor(() => {
      expect(recordReads()).toBe(2);
    });
    await backgroundRead();
    expect(recordReads()).toBe(2);
    // Check now: one more.
    await user.click(await within(panel()).findByRole("button", { name: "Check now" }));
    await vi.waitFor(() => {
      expect(recordReads()).toBe(3);
    });
    await backgroundRead();
    expect(recordReads()).toBe(3);
    // A failed read, then a check: still one read per check.
    fake.answerWith("email/own-domain:get", () => HttpResponse.error());
    await user.click(within(panel()).getByRole("button", { name: "Show the records again" }));
    await within(panel()).findByText("The DNS records could not be read.");
    expect(recordReads()).toBe(4);
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    await vi.waitFor(() => {
      expect(recordReads()).toBe(5);
    });
    await backgroundRead();
    expect(recordReads()).toBe(5);
  });

  it("The_first_check_of_a_new_domain_is_confirmed_and_shows_no_earlier_result", async () => {
    const { fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    // A's first check is refused.
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    await within(panel()).findByRole("button", { name: "Check now" });
    // Another domain, B: the server keeps A's check on domain-verified.
    await user.click(within(rail()).getByRole("button", { name: /Request the store's domain/ }));
    await user.click(await within(panel()).findByRole("button", { name: "Use a different domain" }));
    await user.type(within(panel()).getByRole("textbox", { name: /Different domain/ }), "cedar-motors.example.com");
    await user.click(within(panel()).getByRole("button", { name: "Request this domain instead" }));
    await user.click(within(dialog()).getByRole("button", { name: "Use this domain instead" }));
    await within(panel()).findByRole("table", { name: "DNS records for cedar-motors.example.com" });
    fake.publishRecords("cedar-motors.example.com");
    fake.publishDmarc("cedar-motors.example.com");
    await user.click(within(rail()).getByRole("button", { name: /Verify the store's domain/ }));
    // Not "Check now", no earlier reason, and the DMARC row is not A's result.
    expect(await within(panel()).findByRole("button", { name: "Verify the domain" })).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Check now" })).not.toBeInTheDocument();
    expect(within(panel()).queryByText("SendGrid did not find all the DNS records yet.")).not.toBeInTheDocument();
    expect(within(panel()).getByText(/This domain has not been checked yet/)).toBeInTheDocument();
    expect(within(rail()).getByRole("button", { name: /Verify the store's domain/ })).toHaveTextContent("Not started");
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    expect(within(dialog()).getByText(/Once the records check out, Example North Store sends email from cedar-motors\.example\.com at once/)).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect(await within(panel()).findByText(/The domain is verified and in use for Example North Store/)).toBeInTheDocument();
  });

  it("Codes_for_support_are_given_by_the_outcome_when_the_step_shows_none", async () => {
    // Fix round 1 (M1): the verify row's code is an earlier domain's, so the step reads Not started and shows no code. A refusal with
    // that same code must still give its code for support in the outcome.
    const rows: StepRowFixture[] = [
      ...accountDone,
      { track: "EmailRooftopDomain", rooftopId: north, step: "domain-verified", status: "ActionRequired", lastError: "sendgrid-auth-failed", updatedAt: "2026-12-10T14:00:00Z" },
      { track: "EmailRooftopDomain", rooftopId: north, step: "domain-requested", status: "Done", providerRef: domain, updatedAt: "2026-12-10T14:05:00Z" },
    ];
    const { fake, user } = await open({ rows }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    expect(within(rail()).getByRole("button", { name: /Verify the store's domain/ })).toHaveTextContent("Not started");
    fake.answerWith("email/own-domain/verify", () => problemResponse(409, "provisioning-failed", "Refused.", { reasonCode: "sendgrid-auth-failed" }));
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect(await within(panel()).findByText("Code for support: sendgrid-auth-failed")).toBeInTheDocument();
    expect(within(panel()).getAllByText("Code for support: sendgrid-auth-failed")).toHaveLength(1);
  });

  it("A_domain_requested_again_needs_a_new_first_check", async () => {
    // Fix round 1 (I1): verify A, use B, then A again. The earlier check of A belongs to the earlier request: the re-requested A's
    // first check is confirmed again and the old row is not shown as its result.
    const { user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    await within(panel()).findByRole("button", { name: "Check now" });
    const useInstead = async (name: string) => {
      await user.click(within(rail()).getByRole("button", { name: /Request the store's domain/ }));
      await user.click(await within(panel()).findByRole("button", { name: "Use a different domain" }));
      await user.type(within(panel()).getByRole("textbox", { name: /Different domain/ }), name);
      await user.click(within(panel()).getByRole("button", { name: "Request this domain instead" }));
      await user.click(within(dialog()).getByRole("button", { name: "Use this domain instead" }));
      await within(panel()).findByRole("table", { name: `DNS records for ${name}` });
    };
    await useInstead("cedar-motors.example.com");
    await useInstead(domain);
    await user.click(within(rail()).getByRole("button", { name: /Verify the store's domain/ }));
    expect(await within(panel()).findByRole("button", { name: "Verify the domain" })).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Check now" })).not.toBeInTheDocument();
    expect(within(panel()).queryByText("SendGrid did not find all the DNS records yet.")).not.toBeInTheDocument();
    expect(within(panel()).getByText(/This domain has not been checked yet/)).toBeInTheDocument();
    expect(within(rail()).getByRole("button", { name: /Verify the store's domain/ })).toHaveTextContent("Not started");
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    expect(within(dialog()).getByRole("heading", { name: `Verify ${domain} for Example North Store?` })).toBeInTheDocument();
  });

  it("A_check_of_the_new_domain_that_ends_as_the_old_one_did_counts_as_checked", async () => {
    // Task 16: the server does not stamp a check that leaves the row as it was, so a check of domain B ending exactly as A's last check
    // looked older than B's request. A check made here of the domain requested now counts as checked, whatever the row's time says.
    const { fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    await within(panel()).findByRole("button", { name: "Check now" });
    await user.click(within(rail()).getByRole("button", { name: /Request the store's domain/ }));
    await user.click(await within(panel()).findByRole("button", { name: "Use a different domain" }));
    await user.type(within(panel()).getByRole("textbox", { name: /Different domain/ }), "cedar-motors.example.com");
    await user.click(within(panel()).getByRole("button", { name: "Request this domain instead" }));
    await user.click(within(dialog()).getByRole("button", { name: "Use this domain instead" }));
    await within(panel()).findByRole("table", { name: "DNS records for cedar-motors.example.com" });
    await user.click(within(rail()).getByRole("button", { name: /Verify the store's domain/ }));

    // B's first check is confirmed and ends as A's did (records not found yet).
    await user.click(await within(panel()).findByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect((await within(panel()).findAllByText("SendGrid did not find all the DNS records yet.")).length).toBeGreaterThan(0);
    expect(await within(panel()).findByRole("button", { name: "Check now" })).toBeInTheDocument();
    expect(within(panel()).queryByText(/This domain has not been checked yet/)).not.toBeInTheDocument();
    expect(within(rail()).getByRole("button", { name: /Verify the store's domain/ })).not.toHaveTextContent("Not started");

    // The next check is not confirmed again, and it still counts after moving to another step and back.
    await user.click(within(rail()).getByRole("button", { name: /Request the store's domain/ }));
    await user.click(within(rail()).getByRole("button", { name: /Verify the store's domain/ }));
    fake.publishRecords("cedar-motors.example.com");
    fake.publishDmarc("cedar-motors.example.com");
    await user.click(await within(panel()).findByRole("button", { name: "Check now" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(await within(panel()).findByText(/The domain is verified and in use for Example North Store/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("After_a_reload_a_domain_requested_since_its_last_check_needs_the_confirmation", async () => {
    const rows: StepRowFixture[] = [
      ...accountDone,
      { track: "EmailRooftopDomain", rooftopId: north, step: "domain-verified", status: "ActionRequired", lastError: "dmarc-missing", updatedAt: "2026-12-10T14:00:00Z" },
      { track: "EmailRooftopDomain", rooftopId: north, step: "domain-requested", status: "Done", providerRef: "cedar-motors.example.com", updatedAt: "2026-12-10T14:05:00Z" },
    ];
    const { user } = await open({ rows }, { store: north, step: "store-domain-verified" });
    const table = await within(panel()).findByRole("table", { name: "DNS records for cedar-motors.example.com" });
    expect(within(within(table).getByRole("row", { name: /_dmarc\./ })).getByText("Checked once the records above are found")).toBeInTheDocument();
    expect(within(panel()).queryByText("The DNS records were found, but the domain has no usable DMARC record.")).not.toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    expect(within(dialog()).getByRole("heading", { name: "Verify cedar-motors.example.com for Example North Store?" })).toBeInTheDocument();
  });

  // ---- final review O-I3: every check reads the domain request again first ----

  /** The page shows A, already checked once here (so it offers "Check now"). */
  async function checkedOnce() {
    const opened = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    await opened.user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await opened.user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    await within(panel()).findByRole("button", { name: "Check now" });
    return opened;
  }
  const other = "cedar-motors.example.com";
  /** Another staff member (or tab) requests `name` for the store behind this page's back. */
  const requestedElsewhere = (fake: Awaited<ReturnType<typeof open>>["fake"], name: string) => {
    fake.setStep({ track: "EmailRooftopDomain", rooftopId: north, step: "domain-requested", status: "Done", providerRef: name });
  };
  const changedWords = "The domain request changed since this page showed it, so nothing was checked.";

  it("Check_now_on_a_stale_page_sends_nothing_after_another_staff_member_switched_the_domain", async () => {
    const { fake, user } = await checkedOnce();
    requestedElsewhere(fake, other);
    fake.publishRecords(other);
    fake.publishDmarc(other);
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    expect(await within(panel()).findByText(changedWords)).toBeInTheDocument();
    expect(writes(fake, "email/own-domain/verify")).toHaveLength(1);
    // The step shows the domain requested now, whose first check is confirmed.
    expect(within(panel()).getByText(`Domain: ${other}`)).toBeInTheDocument();
    expect(within(panel()).getByRole("button", { name: "Verify the domain" })).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Check now" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    expect(within(dialog()).getByRole("heading", { name: `Verify ${other} for Example North Store?` })).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect(await within(panel()).findByText(/The domain is verified and in use for Example North Store/)).toBeInTheDocument();
    expect(writes(fake, "email/own-domain/verify")).toHaveLength(2);
  });

  it("A_confirmed_verify_sends_nothing_when_the_domain_was_switched_while_the_dialog_was_open", async () => {
    const { fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    expect(within(dialog()).getByRole("heading", { name: `Verify ${domain} for Example North Store?` })).toBeInTheDocument();
    requestedElsewhere(fake, other);
    fake.publishRecords(other);
    fake.publishDmarc(other);
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect(await within(panel()).findByText(changedWords)).toBeInTheDocument();
    expect(writes(fake, "email/own-domain/verify")).toEqual([]);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(within(panel()).getByText(`Domain: ${other}`)).toBeInTheDocument();
    expect(within(panel()).getByRole("button", { name: "Verify the domain" })).toBeInTheDocument();
  });

  it("The_same_domain_requested_again_by_another_tab_needs_the_confirmation", async () => {
    const { fake, user } = await checkedOnce();
    requestedElsewhere(fake, other);
    requestedElsewhere(fake, domain);
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    expect(await within(panel()).findByText(changedWords)).toBeInTheDocument();
    expect(writes(fake, "email/own-domain/verify")).toHaveLength(1);
    expect(within(panel()).getByText(`Domain: ${domain}`)).toBeInTheDocument();
    expect(within(panel()).getByRole("button", { name: "Verify the domain" })).toBeInTheDocument();
    expect(within(panel()).getByText(/This domain has not been checked yet/)).toBeInTheDocument();
  });

  it("A_failed_read_before_a_check_sends_nothing", async () => {
    const { fake, user } = await checkedOnce();
    fake.answerWith("", () => problemResponse(503, "unavailable", "The service is unavailable."));
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    expect(await within(panel()).findByText(/The setup status could not be read just before sending/)).toBeInTheDocument();
    expect(writes(fake, "email/own-domain/verify")).toHaveLength(1);
  });

  it("Check_now_sends_nothing_when_its_read_is_cancelled_by_leaving_the_tab", async () => {
    // Narrow patch: leaving the tab cancels the read before sending; a cancelled read is not a read.
    const { fake, user } = await checkedOnce();
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let held = false;
    fake.answerWith("", async () => {
      held = true;
      await gate;
      return HttpResponse.json(fake.overview());
    });
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    await vi.waitFor(() => {
      expect(held).toBe(true);
    });
    await user.click(within(screen.getByRole("navigation", { name: "Dealer sections" })).getByRole("link", { name: "Contract limits" }));
    await screen.findByRole("heading", { level: 2, name: "Contract limits" });
    fake.answerWith("", undefined);
    release();
    await appSettled();
    expect(writes(fake, "email/own-domain/verify")).toHaveLength(1);
  });

  it("A_check_that_ends_while_the_person_is_elsewhere_shows_its_result_on_return", async () => {
    // Final review O-m2: the request a check was of is kept with its outcome, not by the step's panel.
    const { fake, user } = await checkedOnce();
    fake.publishRecords(domain);
    const release = fake.holdActions();
    await user.click(within(panel()).getByRole("button", { name: "Check now" }));
    await waitFor(() => {
      expect(writes(fake, "email/own-domain/verify")).toHaveLength(2);
    });
    await user.click(within(rail()).getByRole("button", { name: /Request the store's domain/ }));
    await within(panel()).findByText(/Domain for Example North Store/);
    release();
    // The check ends while the person is on the other step: announced there.
    expect(await within(screen.getByTestId("wizard-announcer")).findByText(/no usable DMARC record/)).toBeInTheDocument();
    await user.click(within(rail()).getByRole("button", { name: /Verify the store's domain/ }));
    // Said twice: by the step's status (its reason) and by the outcome of this person's check, shown on return.
    await waitFor(() => {
      expect(within(panel()).getAllByText("The DNS records were found, but the domain has no usable DMARC record.")).toHaveLength(2);
    });
  });

  it("A_refusal_of_the_dealers_domain_names_the_dealers_step_with_a_way_there", async () => {
    // Final review O-m1: a dealer-domain step's blocking step is looked up in its own track first.
    const { fake, user } = await open({ rows: [...accountDone, ...requested(null)] }, { step: "group-domain-verified" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    fake.answerWith("email/own-domain/verify", () =>
      problemResponse(409, "onboarding-out-of-order", "An earlier onboarding step is not done.", { blockingStep: "domain-requested", reasonCode: "out-of-order" }),
    );
    await user.click(within(panel()).getByRole("button", { name: "Verify the domain" }));
    await user.click(within(dialog()).getByRole("button", { name: "Verify the domain" }));
    expect(await within(panel()).findByText('Finish "Request the dealer\'s domain" first.')).toBeInTheDocument();
    await user.click(within(panel()).getByRole("button", { name: "Go to Request the dealer's domain" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: /Request the dealer's domain/ })).toHaveFocus();
    });
  });

  it("First_verify_says_what_happens_at_once", async () => {
    const { user } = await open({ rows: [...accountDone, ...requested(null, "cedar.example.com")] }, { step: "group-domain-verified" });
    await user.click(await within(panel()).findByRole("button", { name: "Verify the domain" }));
    expect(
      within(dialog()).getByText(
        "Once the records check out, every store of Cedar Fictional Motors without a domain of its own sends email from cedar.example.com at once, even though the Test email and Go live steps are not done.",
      ),
    ).toBeInTheDocument();
    expect(within(dialog()).getByText("Do this only when the dealer is ready for those stores to send email.")).toBeInTheDocument();
  });

  it("Use_a_different_domain_before_verification_says_what_happens", async () => {
    const rows: StepRowFixture[] = [
      ...accountDone,
      ...requested(),
      { track: "EmailRooftopDomain", rooftopId: north, step: "domain-verified", status: "ActionRequired", lastError: "domain-not-verified" },
    ];
    const { fake, user } = await open({ rows }, { store: north, step: "store-domain-requested" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    await user.click(within(panel()).getByRole("button", { name: "Use a different domain" }));
    await user.type(within(panel()).getByRole("textbox", { name: /Different domain/ }), "cedar-motors.example.com");
    await user.click(within(panel()).getByRole("button", { name: "Request this domain instead" }));
    expect(within(dialog()).getByRole("heading", { name: `Use cedar-motors.example.com instead of ${domain}?` })).toBeInTheDocument();
    expect(within(dialog()).getByText(/The DNS records for cedar-north\.example\.com are no longer used for Example North Store/)).toBeInTheDocument();
    expect(within(dialog()).getByText(/They stay set up in SendGrid/)).toBeInTheDocument();
    expect(within(dialog()).getByText("The dealer must publish the new records, and the domain must be verified again.")).toBeInTheDocument();
    expect(within(dialog()).getByText(/The new domain has not been checked yet; its first check is confirmed again/)).toBeInTheDocument();
    await user.click(within(dialog()).getByRole("button", { name: "Use this domain instead" }));
    expect(await within(panel()).findByRole("table", { name: "DNS records for cedar-motors.example.com" })).toBeInTheDocument();
    expect(within(panel()).queryByRole("textbox", { name: /Different domain/ })).not.toBeInTheDocument();
    expect(writes(fake, "email/own-domain")).toHaveLength(1);

  });

  it("A_verified_domain_cannot_be_changed_here", async () => {
    const rows: StepRowFixture[] = [
      ...accountDone,
      ...requested(),
      { track: "EmailRooftopDomain", rooftopId: north, step: "domain-verified", status: "Done" },
      { track: "EmailRooftopDomain", rooftopId: north, step: "live", status: "Done" },
    ];
    await open({ rows }, { store: north, step: "store-domain-requested" });
    expect(await within(panel()).findByText("The domain is verified. Changing a verified domain needs engineering.")).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: "Use a different domain" })).not.toBeInTheDocument();
  });

  it("Records_are_read_when_the_step_opens_and_on_request_and_errors_are_explained", async () => {
    const { fake, user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-requested" });
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    expect(reads(fake, "email/own-domain")).toHaveLength(1);
    // Not read again by a refocus or an onboarding re-read.
    window.dispatchEvent(new Event("focus"));
    document.dispatchEvent(new Event("visibilitychange"));
    await user.click(within(rail()).getByRole("button", { name: /Verify the store's domain/ }));
    await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    expect(reads(fake, "email/own-domain")).toHaveLength(1);
    // A failed read says so; no answer: nothing changed, show again.
    fake.answerWith("email/own-domain:get", () => HttpResponse.error());
    await user.click(within(panel()).getByRole("button", { name: "Show the records again" }));
    expect(await within(panel()).findByText("The DNS records could not be read.")).toBeInTheDocument();
    fake.answerWith("email/own-domain:get", () => problemResponse(409, "provisioning-failed", "The action could not run.", { reasonCode: "provider-object-missing" }));
    await user.click(within(panel()).getByRole("button", { name: "Show the records again" }));
    expect(await within(panel()).findByText("Something DealerDynamo set up at SendGrid for this dealer no longer exists.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Test_email_never_preselects_a_store_names_it_and_clears_the_address", async () => {
    const logs = (["log", "info", "warn", "error", "debug"] as const).map((level) => vi.spyOn(console, level));
    const { app, fake, user } = await open({ rows: accountDone }, { step: "test-send" });
    const store = await within(panel()).findByRole("combobox", { name: /^Send from/ });
    expect(store).toHaveValue("");
    await user.type(within(panel()).getByRole("textbox", { name: /Email address to send to/ }), customer);
    await user.click(within(panel()).getByRole("button", { name: "Send a test email" }));
    expect(await within(panel()).findByText("Choose the store the test email is sent from.")).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    await user.selectOptions(store, "Example South Store");
    await user.click(within(panel()).getByRole("button", { name: "Send a test email" }));
    expect(within(dialog()).getByRole("heading", { name: `Send a test email to ${customer}?` })).toBeInTheDocument();
    expect(within(dialog()).getByText(/A real email goes now to a real customer's address, from Example South Store/)).toBeInTheDocument();
    expect(within(dialog()).getByText(/Subject: Test email from Example South Store/)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog()).getByRole("button", { name: "Send the test email" }));
    expect(await within(panel()).findByText("The test email was queued to be sent. The result shows on this step once SendGrid reports it.")).toBeInTheDocument();
    expect(writes(fake, "email/test-send")[0]?.body).toEqual({ rooftopId: south, to: customer });
    // While it is being delivered the form is not shown, and that is said (final review O-m7).
    expect(await within(panel()).findByText(/The last test email is still being delivered/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("textbox", { name: /Email address to send to/ })).not.toBeInTheDocument();
    // Delivered: the form is back, with the address cleared.
    fake.setStep({ track: "EmailGroup", step: "test-send", status: "Done" });
    await user.click(within(panel()).getByRole("button", { name: "Refresh now" }));
    expect(await within(panel()).findByRole("textbox", { name: /Email address to send to/ })).toHaveValue("");
    // The address is personal data: kept nowhere.
    expect(JSON.stringify(app.queryClient.getQueryCache().getAll().map((q) => q.state))).not.toContain(customer);
    expect(JSON.stringify(app.queryClient.getMutationCache().getAll().map((m) => m.state))).not.toContain(customer);
    expect(app.locations.join(" ")).not.toContain(customer);
    for (const spy of logs) expect(JSON.stringify(spy.mock.calls)).not.toContain(customer);
  });

  it("Test_email_refusal_is_worded_for_email", async () => {
    const { user } = await open({ rows: accountDone }, { step: "test-send" });
    await user.selectOptions(await within(panel()).findByRole("combobox", { name: /^Send from/ }), "Example North Store");
    await user.type(within(panel()).getByRole("textbox", { name: /Email address to send to/ }), "stranger@example.com");
    await user.click(within(panel()).getByRole("button", { name: "Send a test email" }));
    await user.click(within(dialog()).getByRole("button", { name: "Send the test email" }));
    expect(await within(panel()).findByText("The address does not belong to a customer of this dealer.")).toBeInTheDocument();
  });

  it("Test_email_is_not_offered_for_a_suspended_dealer", async () => {
    await open({ rows: accountDone }, { step: "test-send", dealer: { status: "Suspended" } });
    expect(await within(panel()).findByText(/Suspended/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /test email/ })).not.toBeInTheDocument();
  });

  it("Go_live_is_manual_and_can_be_undone_with_truthful_wording", async () => {
    // North sends from its own verified domain; South from DealerDynamo's.
    const rows: StepRowFixture[] = [
      ...accountDone,
      { track: "EmailGroup", step: "test-send", status: "Done" },
      ...(["domain-requested", "domain-verified", "live"] as const).map((step) => ({
        track: "EmailRooftopDomain" as const,
        rooftopId: north,
        step,
        status: "Done" as const,
        ...(step === "domain-requested" ? { providerRef: domain } : {}),
      })),
    ];
    const { fake, user } = await open({ rows }, { step: "live" });
    await user.click(within(panel()).getByRole("button", { name: "Mark as done" }));
    expect(within(dialog()).getByRole("heading", { name: "Put Cedar Fictional Motors live for email?" })).toBeInTheDocument();
    await user.type(within(dialog()).getByRole("textbox", { name: /Reason/ }), "Test email arrived");
    await user.click(within(dialog()).getByRole("button", { name: "Put live" }));
    await user.click(await within(panel()).findByRole("button", { name: "Take email out of live" }));
    expect(within(dialog()).getByText(/Example South Store stops sending email at once: it sends\s+from DealerDynamo's domain\./)).toBeInTheDocument();
    expect(within(dialog()).getByText(/Example North Store keeps sending: it sends from a verified domain of its own\s+or the dealer's\./)).toBeInTheDocument();
    expect(within(dialog()).getByText(/Single emails from the stores that stop that fall due while email is out of live .* are not sent,\s+not even later\./)).toBeInTheDocument();
    expect(within(dialog()).getByText(/A campaign that is sending from the stores that stop pauses, and carries on if email is put live again within 24 hours; after that its remaining\s+customers are skipped\./)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(within(dialog()).getByRole("textbox", { name: /Reason/ }), "Dealer asked to pause email");
    await user.click(within(dialog()).getByRole("button", { name: "Take out of live" }));
    expect(await within(panel()).findByText("Email is not live: staff took it out of live. Mark this step as done to put it live again.")).toBeInTheDocument();
    expect(writes(fake, "email-group/live").map((r) => (r.body as { status: string }).status)).toEqual(["Done", "ActionRequired"]);
  });

  it("Taking_email_out_of_live_says_when_no_store_stops", async () => {
    const domainRows = (rooftopId: string | null): StepRowFixture[] =>
      (["domain-requested", "domain-verified", "live"] as const).map((step) => ({
        track: rooftopId === null ? ("EmailGroupDomain" as const) : ("EmailRooftopDomain" as const),
        rooftopId,
        step,
        status: "Done" as const,
        ...(step === "domain-requested" ? { providerRef: "cedar.example.com" } : {}),
      }));
    const rows: StepRowFixture[] = [...accountDone, { track: "EmailGroup", step: "test-send", status: "Done" }, { track: "EmailGroup", step: "live", status: "Done" }, ...domainRows(null)];
    const { user } = await open({ rows }, { step: "live" });
    await user.click(within(panel()).getByRole("button", { name: "Take email out of live" }));
    expect(within(dialog()).getByText(/No store stops sending email: every store of Cedar Fictional Motors sends from a verified domain/)).toBeInTheDocument();
    expect(within(dialog()).queryByText(/campaign/)).not.toBeInTheDocument();
  });

  it("Email_not_in_contract_links_to_limits", async () => {
    await open({ entitlements: [] });
    expect(await screen.findByText("Email is not in this dealer's contract, so there is nothing to set up yet.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Add email in Contract limits" })).toHaveAttribute("href", paths.dealerLimits(tenantId));
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Closed_dealer_is_read_only", async () => {
    const { fake } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-requested", dealer: { status: "Closed" } });
    expect(await screen.findByText("This dealer is closed, so nothing on this tab can be changed.")).toBeInTheDocument();
    expect(within(panel()).getByText(/Its DNS records are not read for a closed dealer/)).toBeInTheDocument();
    expect(within(panel()).queryByRole("button", { name: /Show the records|Use a different domain|Request/ })).not.toBeInTheDocument();
    expect(reads(fake, "email/own-domain")).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Switching_the_domain_unit_keeps_the_same_domain_step_and_an_unknown_store_is_dropped", async () => {
    const { app, user } = await open({ rows: accountDone }, { store: north, step: "store-domain-verified" });
    await user.selectOptions(screen.getByRole("combobox", { name: /Own domain for/ }), "The whole group (the dealer's domain)");
    await waitFor(() => {
      expect(app.location()).toContain("step=group-domain-verified");
    });
    expect(app.location()).not.toContain("store=");
    await user.selectOptions(screen.getByRole("combobox", { name: /Own domain for/ }), "Example South Store");
    await waitFor(() => {
      expect(app.location()).toContain("step=store-domain-verified");
    });
    expect(app.location()).toContain(`store=${south}`);
  });

  it("An_unknown_store_in_the_address_is_dropped", async () => {
    const { app } = await open({ rows: accountDone }, { store: fakeRooftopId(9), step: "subuser" });
    await waitFor(() => {
      expect(app.location()).not.toContain("store=");
    });
    expect(app.location()).toContain("step=subuser");
  });

  it("Copying_the_same_item_twice_is_said_twice_and_a_refused_copy_says_so", async () => {
    const { user } = await open({ rows: [...accountDone, ...requested()] }, { store: north, step: "store-domain-requested" });
    const table = await within(panel()).findByRole("table", { name: `DNS records for ${domain}` });
    const host = `em1234.${domain}`;
    const button = within(table).getByRole("button", { name: `Copy the host ${host}` });
    const announcer = () => screen.getByText((_, element) => element?.getAttribute("aria-live") === "polite" && element.textContent.startsWith(`Copied the host ${host}.`));
    await user.click(button);
    const first = (await waitFor(announcer)).textContent;
    await user.click(button);
    await waitFor(() => {
      expect(announcer().textContent).not.toBe(first);
    });
    vi.spyOn(navigator.clipboard, "writeText").mockRejectedValue(new Error("refused"));
    await user.click(button);
    expect(await screen.findByText(/Copying did not work here\. Select the text and copy it yourself\./)).toBeInTheDocument();
  });

  it("Another_test_email_on_a_done_step_that_is_not_live_says_it_waits_again", async () => {
    const { user } = await open({ rows: [...accountDone, { track: "EmailGroup", step: "test-send", status: "Done" }] }, { step: "test-send" });
    await user.selectOptions(within(panel()).getByRole("combobox", { name: /^Send from/ }), "Example North Store");
    await user.type(within(panel()).getByRole("textbox", { name: /Email address to send to/ }), customer);
    await user.click(within(panel()).getByRole("button", { name: "Send another test email" }));
    expect(within(dialog()).getByText("This step goes back to waiting until the new email is delivered, and email cannot be put live until then.")).toBeInTheDocument();
  });

  it("A_suspended_dealers_test_email_says_it_would_not_be_sent", async () => {
    await open({ rows: accountDone }, { step: "test-send", dealer: { status: "Suspended" } });
    expect(within(panel()).getByText("The dealer is Suspended, so a test email would not be sent. It can be sent once the dealer is reactivated.")).toBeInTheDocument();
  });
});
