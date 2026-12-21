import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { crmStore, crmStoreIds, exampleStore } from "../../../test/fixtures/crm";
import { customer360, customerIdOf, sensitiveFixture, type Customer360 } from "../../../test/fixtures/crmCustomers";
import { appSettled } from "../../../test/settled";
import { crmKeys } from "../crmKeys";

/** The CRM feature's own source files (not tests), by path from this folder's parent. */
const crmSources = import.meta.glob<string>(["../**/*.ts", "../**/*.tsx", "!../**/*.test.ts", "!../**/*.test.tsx"], {
  query: "?raw",
  import: "default",
  eager: true,
});

const id = customerIdOf(1);
const readOnly = crmStore({ ...exampleStore, roles: ["Office"], permissions: ["customer.read"] });

/** `null`: no such customer (the server answers 404). */
async function openCustomer(customer: Customer360 | null = customer360(1), options: CrmAreaOptions = {}, path = `/crm/customers/${id}`) {
  const app = renderCrmArea(path, { ...options, crm: { ...options.crm, customers: customer === null ? [] : [customer] } });
  if (customer !== null) await screen.findByRole("tab", { name: "Details" });
  return app;
}

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

const header = () => screen.getByRole("heading", { level: 1 }).closest("header")?.parentElement as HTMLElement;

describe("CustomerPage", () => {
  it("Loading_shows_a_status", async () => {
    const app = renderCrmArea(`/crm/customers/${id}`, { crm: { customers: [customer360(1)] } });
    const held = app.crm.hold("GET", `/api/customers/${id}`);
    await held.arrived;
    expect(await screen.findByRole("status", { name: "Loading the customer" })).toBeInTheDocument();
    await axe(document.body).then((result) => {
      expect(result).toHaveNoViolations();
    });
    held.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Jordan Sample" })).toBeInTheDocument();
  });

  it("Not_a_record_id_reads_nothing_and_is_not_found", async () => {
    const app = renderCrmArea("/crm/customers/jordan-sample", { crm: { customers: [customer360(1)] } });
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    await appSettled();
    expect(app.crm.customerRequests).toHaveLength(0);
  });

  it("A_404_shows_the_not_found_page", async () => {
    const app = await openCustomer(null);
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(app.crm.customerRequests.map((r) => `${r.method} ${r.path}`)).toEqual([`GET /api/customers/${id}`]);
    await noAxeViolations();
  });

  it("Failed_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea(`/crm/customers/${id}`, { crm: { customers: [customer360(1)] } });
    app.crm.state.customers.failing[`GET /api/customers/${id}`] = { status: 500, slug: "server-error", title: "Server error.", times: 3 };
    expect(await screen.findByRole("heading", { level: 2, name: "This customer could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Jordan Sample" })).toBeInTheDocument();
  });

  it("Header_shows_name_stage_preference_store_and_the_duplicate_mark", async () => {
    await openCustomer(
      customer360(1, { lifecycleStage: "Customer", preferredContactMethod: "Sms", primaryRooftopId: exampleStore.rooftopId, possibleDuplicate: true }),
    );
    expect(screen.getByRole("heading", { level: 1, name: "Jordan Sample" })).toBeInTheDocument();
    const top = header();
    expect(top).toHaveTextContent("Customer");
    expect(top).toHaveTextContent("Prefers texts");
    expect(top).toHaveTextContent("Primary store: Example Motors");
    expect(top).toHaveTextContent("Possible duplicate");
    expect(within(top).getByRole("button", { name: "Not a duplicate" })).toBeInTheDocument();
    await noAxeViolations();
  });

  it.each([
    { method: "Email" as const, words: "Prefers email" },
    { method: "Call" as const, words: "Prefers calls" },
  ])("Preference $method reads $words", async ({ method, words }) => {
    await openCustomer(customer360(1, { preferredContactMethod: method, primaryRooftopId: crmStoreIds.office }));
    expect(header()).toHaveTextContent(words);
    expect(header()).toHaveTextContent("Primary store: one you do not work at");
    expect(header()).toHaveTextContent("Prospect");
  });

  it("Document_title_is_Customer_never_the_name", async () => {
    await openCustomer();
    await waitFor(() => {
      expect(document.title).toMatch(/^Customer\b/);
    });
    expect(document.title).not.toMatch(/Jordan|Sample/);
  });

  it("A_100_character_name_wraps", async () => {
    const long = "Jordan" + "x".repeat(94);
    await openCustomer(customer360(1, { firstName: null, lastName: long }));
    expect(screen.getByRole("heading", { level: 1, name: long })).toBeInTheDocument();
    // The rule itself (`.header h1 { overflow-wrap: anywhere }`) is checked in config/crmCustomerStyles.test.ts: jsdom lays nothing out.
    expect(header().className.split(" ").some((name) => /(^|_)header(_|$)/.test(name))).toBe(true);
  });

  it("Not_a_duplicate_sends_If_Match_and_clears_the_mark", async () => {
    const user = userEvent.setup();
    const app = await openCustomer(customer360(1, { possibleDuplicate: true }));
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    await waitFor(() => {
      expect(header()).not.toHaveTextContent("Possible duplicate");
    });
    const patch = app.crm.customerRequests.find((r) => r.method === "PATCH");
    expect(patch?.body).toEqual({ possibleDuplicate: false });
    expect(patch?.ifMatch).toBe('"AAAAAAAAB9E="');
    expect(screen.queryByRole("button", { name: "Not a duplicate" })).not.toBeInTheDocument();
    // The button went with the mark: focus is on the page's heading, not lost to the document body.
    expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
  });

  it("The_customer_read_is_never_stored_by_the_browser", async () => {
    // The mock network rebuilds requests, so the cache mode is read where the app hands the request to fetch.
    const sent = vi.spyOn(globalThis, "fetch");
    await openCustomer();
    const reads = sent.mock.calls.map(([request]) => request).filter((r): r is Request => r instanceof Request && new URL(r.url).pathname === `/api/customers/${id}`);
    expect(reads.length).toBeGreaterThan(0);
    expect(reads.every((r) => r.cache === "no-store")).toBe(true);
    sent.mockRestore();
  });

  it("Not_a_duplicate_sends_the_row_version_when_the_answer_has_no_ETag", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea(`/crm/customers/${id}`, { crm: { customers: [customer360(1, { possibleDuplicate: true, rowVersion: "AAAAAAAAB9M=" })] } });
    // A proxy dropped the header.
    app.crm.state.customers.noEtag = true;
    await screen.findByRole("tab", { name: "Details" });
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    await waitFor(() => {
      expect(header()).not.toHaveTextContent("Possible duplicate");
    });
    expect(app.crm.customerRequests.find((r) => r.method === "PATCH")?.ifMatch).toBe('"AAAAAAAAB9M="');
  });

  it("Not_a_duplicate_stale_says_so_and_Reload_reads_again", async () => {
    const user = userEvent.setup();
    const app = await openCustomer(customer360(1, { possibleDuplicate: true }));
    // Someone else changed the customer after the page read it.
    const stored = app.crm.state.customers.customers[0] as Customer360;
    stored.rowVersion = "AAAAAAAAB9I=";
    stored.lifecycleStage = "Customer";
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(header()).toHaveTextContent("Possible duplicate");
    await noAxeViolations();
    await user.click(within(alert).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(header()).toHaveTextContent("Customer");
    });
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    // Nothing was sent again by itself.
    expect(app.crm.customerRequests.filter((r) => r.method === "PATCH")).toHaveLength(1);
  });

  // Final review B Minor 2: the Reload button goes with its banner; focus goes to the page's h1, not the document body.
  it("After_the_Not_a_duplicate_Reload_focus_is_on_the_page_heading", async () => {
    const user = userEvent.setup();
    const app = await openCustomer(customer360(1, { possibleDuplicate: true }));
    const stored = app.crm.state.customers.customers[0] as Customer360;
    stored.rowVersion = "AAAAAAAAB9I=";
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    await user.click(within(await screen.findByRole("alert")).getByRole("button", { name: "Reload" }));
    await waitFor(() => {
      expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
  });

  // Final review B Minor 3: no answer (or a 500) may still have cleared the mark: said as unclear, and the customer is read again.
  it("Not_a_duplicate_with_no_answer_says_we_could_not_tell_and_reads_the_customer_again", async () => {
    const user = userEvent.setup();
    const app = await openCustomer(customer360(1, { possibleDuplicate: true }));
    app.crm.state.customers.failing[`PATCH /api/customers/${id}`] = { status: 0, slug: "", title: "", times: 1, network: true };
    const reads = app.crm.customerRequests.filter((r) => r.method === "GET" && r.path === `/api/customers/${id}`).length;
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("We could not tell whether the change was saved.");
    expect(alert).toHaveTextContent("The customer was read again. Check it before you try again.");
    expect(alert).not.toHaveTextContent("The change was not saved.");
    await waitFor(() => {
      expect(app.crm.customerRequests.filter((r) => r.method === "GET" && r.path === `/api/customers/${id}`).length).toBeGreaterThan(reads);
    });
    expect(app.crm.customerRequests.filter((r) => r.method === "PATCH")).toHaveLength(1);
    await noAxeViolations();
  });

  // Final re-review m1: the answer was lost but the mark was cleared: the re-read removes the pressed button; focus goes to the h1.
  it("An_unclear_Not_a_duplicate_that_did_save_puts_focus_on_the_page_heading", async () => {
    const user = userEvent.setup();
    const app = await openCustomer(customer360(1, { possibleDuplicate: true }));
    app.crm.state.customers.failing[`PATCH /api/customers/${id}`] = { status: 502, slug: "", title: "Bad gateway", times: 1 };
    // The gateway gave up after the server had saved: the stored customer has no mark any more.
    (app.crm.state.customers.customers[0] as Customer360).possibleDuplicate = false;
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("We could not tell whether the change was saved.");
    await waitFor(() => {
      expect(screen.queryByRole("button", { name: "Not a duplicate" })).not.toBeInTheDocument();
    });
    expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
  });

  it("Tabs_are_History_Tasks_and_appointments_then_Details_with_History_shown_on_arrival", async () => {
    await openCustomer();
    const tabs = screen.getByRole("tablist", { name: "Customer" });
    expect(within(tabs).getAllByRole("tab").map((tab) => tab.textContent)).toEqual(["History", "Tasks and appointments", "Details"]);
    expect(screen.getByRole("tab", { name: "History" })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("tabpanel", { name: "History" })).toBeInTheDocument();
  });

  it("A_read_only_person_sees_no_duplicate_control", async () => {
    await openCustomer(customer360(1, { possibleDuplicate: true }), { stores: [readOnly] });
    expect(header()).toHaveTextContent("Possible duplicate");
    expect(screen.queryByRole("button", { name: "Not a duplicate" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Never_shows_keeps_logs_or_sends_the_sensitive_fields", async () => {
    const user = userEvent.setup();
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    const app = await openCustomer(customer360(1, { possibleDuplicate: true }));
    // The server's answer did carry both.
    expect(app.crm.state.customers.customers[0]).toMatchObject(sensitiveFixture);
    const values = Object.values(sensitiveFixture);
    const page = document.body.innerHTML;
    for (const value of values) expect(page).not.toContain(value);
    // The query cache: no key and no value, in any query.
    const cached = JSON.stringify(app.queryClient.getQueryCache().getAll().map((query) => query.state.data));
    expect(cached).not.toMatch(/ssnLast4|sensitiveRowVersion/);
    for (const value of values) expect(cached).not.toContain(value);
    expect(JSON.stringify(app.queryClient.getQueryData(crmKeys.customer(id)))).toContain("Jordan");
    // A write sends neither back.
    await user.click(screen.getByRole("button", { name: "Not a duplicate" }));
    await waitFor(() => {
      expect(app.crm.customerRequests.some((r) => r.method === "PATCH")).toBe(true);
    });
    await appSettled();
    const sent = JSON.stringify(app.crm.customerRequests.map((r) => [r.body, r.ifMatch, r.query]));
    expect(sent).not.toMatch(/ssnLast4|sensitiveRowVersion/);
    for (const value of values) expect(sent).not.toContain(value);
    const said = calls.flatMap((spy) => spy.mock.calls.flat().map((arg) => String(arg))).join("\n");
    for (const value of values) expect(said).not.toContain(value);
    // And after the re-read the write caused, still nowhere.
    const again = JSON.stringify(app.queryClient.getQueryCache().getAll().map((query) => query.state.data));
    for (const value of values) expect(again).not.toContain(value);
    for (const value of values) expect(document.body.innerHTML).not.toContain(value);
  });

  it("Only_the_customer_read_mentions_the_sensitive_fields", () => {
    const files = Object.keys(crmSources);
    expect(files.length).toBeGreaterThan(10);
    expect(files).toContain("../area/CrmShell.tsx");
    const mentioning = files.filter((file) => /ssnLast4|sensitiveRowVersion/.test(crmSources[file] ?? ""));
    expect(mentioning).toEqual(["./customerQueries.ts"]);
  });
});

