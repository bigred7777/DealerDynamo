import { focusManager } from "@tanstack/react-query";
import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaOptions } from "../../../test/crmArea";
import { fakeRealtime } from "../../../test/fakeRealtime";
import {
  appointment,
  crmId,
  crmStore,
  crmStoreIds,
  emptyDay,
  exampleStore,
  fullDay,
  managerCodes,
  newLead,
  reply,
  task,
  type MyDay,
} from "../../../test/fixtures/crm";
import { appSettled } from "../../../test/settled";

const store = exampleStore.rooftopId;
const heading = (name: string) => screen.getByRole("heading", { level: 2, name });
const section = (name: string) => heading(name).closest("section") as HTMLElement;
const rows = (name: string) => within(section(name)).queryAllByRole("listitem");
const uuidPath = /^\/crm\/(leads|customers)\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

async function openMyDay(day: MyDay, options: CrmAreaOptions = {}) {
  const app = renderCrmArea("/crm", { ...options, crm: { myDay: { [store]: day } } });
  expect(await screen.findByRole("heading", { level: 1, name: "My day" })).toBeInTheDocument();
  await screen.findByRole("heading", { level: 2, name: "New leads waiting for you" });
  await appSettled();
  return app;
}

async function noAxeViolations() {
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("MyDayPage", () => {
  it("Loading_shows_the_heading_and_a_status", async () => {
    const app = renderCrmArea("/crm");
    const held = app.crm.hold("GET", "/api/crm/my-day");
    await held.arrived;
    expect(await screen.findByRole("heading", { level: 1, name: "My day" })).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading your day" })).toBeInTheDocument();
    await noAxeViolations();
    held.release();
    expect(await screen.findByText("No new leads waiting.")).toBeInTheDocument();
  });

  it("Error_says_so_and_Try_again_reads_again", async () => {
    const user = userEvent.setup();
    const app = renderCrmArea("/crm");
    app.crm.state.failing = { status: 500, slug: "server-error", title: "Server error.", times: 3 };
    expect(await screen.findByRole("heading", { level: 2, name: "Your day could not be loaded" })).toBeInTheDocument();
    expect(screen.getByRole("alert")).toHaveTextContent("Something went wrong on our side. Try again in a few minutes.");
    await appSettled();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByText("No new leads waiting.")).toBeInTheDocument();
    expect(app.crm.myDayReads()).toBe(4);
  });

  it("A_refusal_reads_who_I_am_again_once", async () => {
    const app = renderCrmArea("/crm");
    app.crm.state.failing = { status: 404, slug: "not-found", title: "Not found.", times: 5 };
    expect(await screen.findByText("This record is not available. It may belong to a store you cannot see.")).toBeInTheDocument();
    await appSettled();
    const meReads = app.account.requests.filter((r) => r.path === "/api/me").length;
    // Once on arrival (the role check) and once after the refusal.
    expect(meReads).toBe(2);
    expect(app.crm.myDayReads()).toBe(1);
    await noAxeViolations();
  });

  // Final review B Minor 6: a failed read has no data, so it always counts as stale: returning to the window must not run it again.
  it("After_a_failed_read_returning_to_the_window_reads_nothing_more", async () => {
    const app = renderCrmArea("/crm");
    app.crm.state.failing = { status: 500, slug: "server-error", title: "Server error.", times: 3 };
    expect(await screen.findByRole("heading", { level: 2, name: "Your day could not be loaded" })).toBeInTheDocument();
    await appSettled();
    const reads = app.crm.myDayReads();
    try {
      for (let i = 0; i < 3; i += 1) {
        act(() => {
          focusManager.setFocused(false);
          focusManager.setFocused(true);
        });
      }
      await appSettled();
      expect(app.crm.myDayReads()).toBe(reads);
    } finally {
      focusManager.setFocused(undefined);
    }
  });

  // Final review B Minor 6: who the person is is read again once per store, not once per visit.
  it("A_refusal_at_another_store_reads_who_I_am_again_once_more", async () => {
    const user = userEvent.setup();
    const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
    const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
    const app = renderCrmArea("/crm", { stores: [harbor, bay] });
    app.crm.state.failing = { status: 404, slug: "not-found", title: "Not found.", times: 50 };
    expect(await screen.findByText("This record is not available. It may belong to a store you cannot see.")).toBeInTheDocument();
    await appSettled();
    const meReads = () => app.account.requests.filter((r) => r.path === "/api/me").length;
    expect(meReads()).toBe(2);
    const other = screen.getByRole<HTMLSelectElement>("combobox", { name: "Store" }).value === harbor.rooftopId ? "Bay Motors" : "Harbor Motors";
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), other);
    await waitFor(() => {
      expect(meReads()).toBe(3);
    });
    await appSettled();
    expect(meReads()).toBe(3);
  });

  it("Losing_lead_read_everywhere_leaves_the_area", async () => {
    const app = renderCrmArea("/crm");
    const held = app.crm.hold("GET", "/api/crm/my-day");
    await held.arrived;
    // Meanwhile an administrator took every CRM permission away.
    app.setStores([crmStore({ ...exampleStore, permissions: [] })]);
    held.release();
    await waitFor(() => {
      expect(app.location()).toBe("/chat");
    });
  });

  it("Every_list_empty_says_so", async () => {
    await openMyDay(emptyDay());
    expect(screen.getByText("Example Motors, 18 Dec 2026")).toBeInTheDocument();
    expect(within(section("New leads waiting for you")).getByText("No new leads waiting.")).toBeInTheDocument();
    expect(within(section("Customers waiting for your reply")).getByText("Nobody is waiting for a reply from you.")).toBeInTheDocument();
    expect(within(section("Your tasks due today or overdue")).getByText("No tasks due today.")).toBeInTheDocument();
    expect(within(section("Your appointments today")).getByText("No appointments today.")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 2, name: "Replies nobody owns" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /See all/ })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Filled_lists_show_each_row_in_store_time", async () => {
    await openMyDay(fullDay());
    const leads = rows("New leads waiting for you");
    expect(leads).toHaveLength(3);
    expect(within(leads[0] as HTMLElement).getByRole("link", { name: "Jordan Sample" })).toHaveAttribute("href", `/crm/leads/${crmId("1", 1)}`);
    expect(leads[0]).toHaveTextContent("Phone call, Sales");
    expect(leads[0]).toHaveTextContent("Waiting 5 minutes");
    expect(leads[2]).toHaveTextContent("Waiting 15 minutes");

    const waiting = rows("Customers waiting for your reply");
    expect(waiting[0]).toHaveTextContent("Text");
    expect(waiting[0]).toHaveTextContent("Waiting 30 minutes");
    expect(waiting[1]).toHaveTextContent("Email");
    expect(waiting[1]).toHaveTextContent("Waiting 1 hour");

    const tasks = rows("Your tasks due today or overdue");
    expect(tasks[0]).toHaveTextContent("Overdue: due 17 Dec 2026, 4:00 PM");
    expect(tasks[0]).toHaveTextContent("High priority");
    expect(tasks[1]).toHaveTextContent("Due 4:00 PM");
    expect(tasks[1]).not.toHaveTextContent("Overdue");

    const appointments = rows("Your appointments today");
    expect(appointments[0]).toHaveTextContent("10:00 AM to 11:00 AM");
    expect(appointments[0]).toHaveTextContent("Scheduled");
    expect(appointments[1]).toHaveTextContent("11:00 AM to 12:00 PM");
    expect(appointments[1]).toHaveTextContent("Confirmed");

    // Everything is shown: no count line, no "See all".
    expect(screen.queryByText(/ of \d+/)).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /See all/ })).not.toBeInTheDocument();
    // People's names are always the viewer here and never shown.
    expect(screen.queryByText(/Dana Example/)).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_task_due_exactly_at_the_store_s_midnight_is_today_and_a_moment_before_is_overdue", async () => {
    // 18 Dec 2026 starts at 05:00 UTC in Eastern Time.
    await openMyDay(
      emptyDay({
        tasks: {
          items: [task(1, { title: "Call back about the trade-in", dueAt: "2026-12-18T04:59:00Z" }), task(2, { title: "Send the brochure", dueAt: "2026-12-18T05:00:00Z" })],
          total: 2,
        },
      }),
    );
    const tasks = rows("Your tasks due today or overdue");
    expect(tasks[0]).toHaveTextContent("Overdue: due 17 Dec 2026, 11:59 PM");
    expect(tasks[1]).toHaveTextContent("Due 12:00 AM");
    expect(tasks[1]).not.toHaveTextContent("Overdue");
  });

  it("More_than_ten_shows_the_count_and_See_all", async () => {
    await openMyDay({
      ...fullDay({ more: true, manager: true }),
      waiting: { items: [reply(1)], total: 14 },
      appointments: { items: [appointment(1)], total: 11 },
      unowned: { items: [reply(5)], total: 13 },
    });
    expect(rows("New leads waiting for you")).toHaveLength(10);
    expect(within(section("New leads waiting for you")).getByText("10 of 12")).toBeInTheDocument();
    expect(within(section("New leads waiting for you")).getByRole("link", { name: "See all: New leads waiting for you" })).toHaveAttribute(
      "href",
      "/crm/leads?status=New&assigned=me",
    );
    expect(within(section("Your tasks due today or overdue")).getByText("10 of 12")).toBeInTheDocument();
    expect(within(section("Your tasks due today or overdue")).getByRole("link", { name: "See all: Your tasks due today or overdue" })).toHaveAttribute(
      "href",
      "/crm/tasks?due=today",
    );
    expect(within(section("Your appointments today")).getByRole("link", { name: "See all: Your appointments today" })).toHaveAttribute(
      "href",
      "/crm/appointments?with=me",
    );
    // No page lists these: the count says the order instead.
    expect(within(section("Customers waiting for your reply")).getByText("1 of 14, longest waiting first")).toBeInTheDocument();
    expect(within(section("Customers waiting for your reply")).queryByRole("link", { name: /See all/ })).not.toBeInTheDocument();
    expect(within(section("Replies nobody owns")).getByText("1 of 13, longest waiting first")).toBeInTheDocument();
    expect(within(section("Replies nobody owns")).queryByRole("link", { name: /See all/ })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("A_store_with_no_time_zone_shows_the_other_lists_and_says_why", async () => {
    await openMyDay({ ...fullDay(), today: null, tasks: null, appointments: null }, { stores: [crmStore({ ...exampleStore, timeZone: "" })] });
    const note = "This store has no time zone set, so we cannot tell which tasks and appointments are today's.";
    expect(within(section("Your tasks due today or overdue")).getByText(note)).toBeInTheDocument();
    expect(within(section("Your appointments today")).getByText(note)).toBeInTheDocument();
    expect(rows("New leads waiting for you")).toHaveLength(3);
    expect(rows("Customers waiting for your reply")).toHaveLength(2);
    expect(within(screen.getByRole("main")).getByText("Example Motors")).toBeInTheDocument();
    expect(screen.getByText("This store has no time zone set. Times are in your own time zone.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Replies_nobody_owns_show_for_a_manager_filled_and_empty", async () => {
    const managerStore = crmStore({ ...exampleStore, permissions: managerCodes });
    await openMyDay(fullDay({ manager: true }), { stores: [managerStore] });
    const unowned = rows("Replies nobody owns");
    expect(unowned).toHaveLength(1);
    expect(within(unowned[0] as HTMLElement).getByRole("link")).toHaveAttribute("href", `/crm/leads/${crmId("1", 105)}`);
    await noAxeViolations();
  });

  it("Replies_nobody_owns_empty_says_every_reply_has_an_owner", async () => {
    await openMyDay(emptyDay({ unowned: { items: [], total: 0 } }), { stores: [crmStore({ ...exampleStore, permissions: managerCodes })] });
    expect(within(section("Replies nobody owns")).getByText("Every reply has an owner.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Replies_nobody_owns_is_absent_when_the_server_sends_none", async () => {
    await openMyDay(fullDay());
    expect(screen.queryByRole("heading", { level: 2, name: "Replies nobody owns" })).not.toBeInTheDocument();
    expect(screen.queryByText("Every reply has an owner.")).not.toBeInTheDocument();
  });

  it("A_customer_with_no_name_reads_Customer_with_no_name", async () => {
    await openMyDay(
      emptyDay({
        newLeads: { items: [{ ...newLead(1), customerDisplayName: null }], total: 1 },
        waiting: { items: [reply(1, { customerDisplayName: null })], total: 1 },
        tasks: { items: [task(1, { customerDisplayName: null, assignedUserDisplayName: "Name unavailable" })], total: 1 },
        appointments: { items: [appointment(1, { customerDisplayName: "  ", userDisplayName: "Name unavailable" })], total: 1 },
      }),
    );
    expect(within(section("New leads waiting for you")).getByRole("link", { name: "Customer with no name" })).toBeInTheDocument();
    expect(within(section("Customers waiting for your reply")).getByRole("link", { name: "Customer with no name" })).toBeInTheDocument();
    expect(within(section("Your tasks due today or overdue")).getByText("Customer with no name")).toBeInTheDocument();
    expect(within(section("Your appointments today")).getByRole("link", { name: "Customer with no name" })).toBeInTheDocument();
    expect(screen.queryByText("Name unavailable")).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Rows_link_by_id_only", async () => {
    await openMyDay(fullDay({ manager: true }), { stores: [crmStore({ ...exampleStore, permissions: managerCodes })] });
    const links = screen
      .getAllByRole("link")
      .map((link) => link.getAttribute("href") ?? "")
      .filter((href) => href.startsWith("/crm/") && !["/crm/leads", "/crm/customers", "/crm/tasks", "/crm/appointments", "/crm/showroom", "/crm/dashboard"].includes(href));
    expect(links.length).toBeGreaterThan(5);
    for (const href of links) {
      expect(href).toMatch(uuidPath);
    }
  });

  it("A_reply_without_a_lead_links_to_the_customer", async () => {
    await openMyDay(fullDay());
    const second = rows("Customers waiting for your reply")[1] as HTMLElement;
    expect(within(second).getByRole("link")).toHaveAttribute("href", `/crm/customers/${crmId("c", 102)}`);
  });

  it("Rows_are_plain_text_where_the_person_cannot_open_the_page", async () => {
    // A custom role: leads without customer.read anywhere.
    const leadsOnly = crmStore({ ...exampleStore, roles: ["Custom"], permissions: ["lead.read", "lead.write"] });
    await openMyDay(
      {
        ...fullDay(),
        tasks: { items: [task(1, { leadId: null }), task(2, { leadId: null, customerId: null, opportunityId: crmId("9", 1) })], total: 2 },
      },
      { stores: [leadsOnly] },
    );
    const waiting = rows("Customers waiting for your reply");
    expect(within(waiting[0] as HTMLElement).getByRole("link")).toHaveAttribute("href", `/crm/leads/${crmId("1", 101)}`);
    expect(within(waiting[1] as HTMLElement).queryByRole("link")).not.toBeInTheDocument();
    expect(waiting[1]).toHaveTextContent("Avery Fictional");
    for (const row of rows("Your tasks due today or overdue")) {
      expect(within(row).queryByRole("link")).not.toBeInTheDocument();
    }
    for (const row of rows("Your appointments today")) {
      expect(within(row).queryByRole("link")).not.toBeInTheDocument();
    }
    // The menu agrees: no Customers.
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).queryByRole("link", { name: "Customers" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Appointment_times_are_in_the_store_zone_for_a_Pacific_viewer", async () => {
    await openMyDay(fullDay(), { viewerZone: "America/Los_Angeles" });
    expect(rows("Your appointments today")[0]).toHaveTextContent("10:00 AM to 11:00 AM");
    expect(rows("Your tasks due today or overdue")[1]).toHaveTextContent("Due 4:00 PM");
    expect(screen.getByText("Times are in Eastern Time, the store's time zone.")).toBeInTheDocument();
    await noAxeViolations();
  });

  it("Times_follow_a_Pacific_store", async () => {
    const pacific = crmStore({ ...exampleStore, timeZone: "America/Los_Angeles" });
    await openMyDay(fullDay(), { stores: [pacific] });
    expect(rows("Your appointments today")[0]).toHaveTextContent("7:00 AM to 8:00 AM");
    expect(rows("Your tasks due today or overdue")[1]).toHaveTextContent("Due 1:00 PM");
    expect(screen.getByText("Times are in Pacific Time, the store's time zone.")).toBeInTheDocument();
  });

  it("Changing_to_a_store_without_lead_read_moves_to_customers", async () => {
    const user = userEvent.setup();
    const office = crmStore({ rooftopId: crmStoreIds.office, name: "Harbor Office", roles: ["Office"], permissions: ["customer.read"] });
    const app = await openMyDay(fullDay(), { stores: [exampleStore, office] });
    await user.selectOptions(screen.getByRole("combobox", { name: "Store" }), "Harbor Office");
    await waitFor(() => {
      expect(app.location()).toBe("/crm/customers");
    });
    expect(within(screen.getByRole("navigation", { name: "Main menu" })).getAllByRole("link").map((l) => l.textContent)).toEqual([
      "Customers",
      "Tasks",
      "Chat",
    ]);
    await appSettled();
    expect(app.crm.myDayReads(crmStoreIds.office)).toBe(0);
  });

  it("No_refetch_loop", async () => {
    const user = userEvent.setup();
    const app = await openMyDay(fullDay());
    expect(app.crm.myDayReads()).toBe(1);
    const nav = screen.getByRole("navigation", { name: "Main menu" });
    // Away (a page of the area) and back within the fresh period: no second read.
    await user.click(within(nav).getByRole("link", { name: "Leads" }));
    await user.click(within(nav).getByRole("link", { name: "My day" }));
    expect(await screen.findByRole("heading", { level: 2, name: "New leads waiting for you" })).toBeInTheDocument();
    await appSettled();
    expect(app.crm.myDayReads()).toBe(1);
  });

  it("A_push_re_reads_My_day_after_the_pause_and_shows_the_new_lead", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const app = await openMyDay(emptyDay());
      await waitFor(() => {
        expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
      });
      expect(rows("New leads waiting for you")).toHaveLength(0);
      // A colleague's lead is routed to this person's store; the server tells everyone.
      app.crm.state.myDay[store] = emptyDay({ newLeads: { items: [newLead(1)], total: 1 } });
      act(() => {
        fakeRealtime().emitCrm("notify", "crm.lead.created", { leadId: newLead(1).leadId, customerId: newLead(1).customerId, rooftopId: store });
      });
      await act(async () => {
        await vi.advanceTimersByTimeAsync(5000);
      });
      expect(await within(section("New leads waiting for you")).findByText(newLead(1).customerDisplayName ?? "")).toBeInTheDocument();
      expect(app.crm.myDayReads()).toBe(2);
      await appSettled();
      await noAxeViolations();
    } finally {
      vi.useRealTimers();
    }
  });
});
