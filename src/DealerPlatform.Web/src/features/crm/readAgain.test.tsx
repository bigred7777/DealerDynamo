import { onlineManager } from "@tanstack/react-query";
import { act, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { renderCrmArea, type CrmAreaResult } from "../../test/crmArea";
import { harborManager, morgan as tasksColleague, pageTask, taskWorld } from "../../test/crmTasks";
import { colleague, customerTask, exampleManager, leadDetail, me, openLead, openWork, workspaceCustomer, workspaceStoreId, type LeadPageOptions } from "../../test/crmWorkspace";
import { crmStoreIds } from "../../test/fixtures/crm";
import { customer360 } from "../../test/fixtures/crmCustomers";
import { appSettled } from "../../test/settled";

/**
 * After an unclear outcome a screen says that it read the record again only when that read was answered: not when the connection is gone
 * (the read waits), and not when the read fails. Every screen of the area outside the showroom that says so. All people are made up.
 */
type App = CrmAreaResult;
type User = ReturnType<typeof userEvent.setup>;

const dialog = () => screen.getByRole("dialog");
const press = (user: User, name: string, inside: HTMLElement = document.body) => user.click(within(inside).getByRole("button", { name }));
const customer = workspaceCustomer();
const customerPath = `/api/customers/${customer.id}`;
const failure = (times: number) => ({ status: 500, slug: "server-error", title: "Failed.", times });
/** A read is tried three times. */
const failCustomer = (app: App) => {
  app.crm.state.customers.failing[`GET ${customerPath}`] = failure(3);
};
const failLead = (app: App) => {
  app.crm.state.leads.refuse.getLead = { status: 500, slug: "server-error", times: 3 };
};
const failOpportunity = (app: App) => {
  app.crm.state.leads.refuse.getOpportunity = { status: 500, slug: "server-error", times: 3 };
};
const failTasks = (app: App) => {
  app.crm.state.work.refuse.listTasks = { status: 500, slug: "server-error", times: 9 };
};
const refuseLead = (app: App, write: "changeLeadStatus" | "assignLead" | "changeOpportunityStage") => {
  app.crm.state.leads.refuse[write] = { status: 502, slug: "bad-gateway" };
};

async function openDetails(user: User, shown = customer) {
  const app = renderCrmArea(`/crm/customers/${shown.id}`, { crm: { customers: [shown] } });
  await user.click(await screen.findByRole("tab", { name: "Details" }));
  await appSettled();
  return app;
}
const section = (name: string) => screen.getByRole("heading", { level: 2, name }).closest("section") as HTMLElement;
const point = (text: string) => screen.getByText(text).closest("li") as HTMLElement;

const leadPanel = () => screen.getByRole("region", { name: "Lead" });
async function openLeadPage(options: LeadPageOptions = {}) {
  const app = await openLead(options);
  await within(leadPanel()).findByRole("heading", { name: "Status" });
  await appSettled();
  return app;
}
async function typeReason(user: User) {
  await user.type(within(dialog()).getByRole("textbox", { name: /^Reason/ }), "Moved away");
}

interface Site {
  what: string;
  /** Opens the page and goes as far as the last press; the write it sends is unclear. */
  open: (user: User) => Promise<App>;
  send: (user: User) => Promise<void>;
  failReads: (app: App) => void;
  title: string;
  record: "customer" | "customer's consent" | "lead" | "opportunity" | "tasks";
}

const sites: Site[] = [
  {
    what: "Reassign task",
    open: async (user) => {
      const world = taskWorld({ tasks: [pageTask(1)], people: { [crmStoreIds.harbor]: [me, tasksColleague] } });
      const app = renderCrmArea("/crm/tasks", { stores: [harborManager], crm: world });
      await user.click(await screen.findByRole("button", { name: "Reassign" }));
      await appSettled();
      await user.selectOptions(within(dialog()).getByRole("combobox"), tasksColleague.displayName);
      app.crm.state.work.refuse.assignTask = { status: 500, slug: "server-error" };
      return app;
    },
    send: (user) => press(user, "Reassign", dialog()),
    failReads: failTasks,
    title: "We could not tell whether the task was reassigned.",
    record: "tasks",
  },
  ...(["Complete", "Cancel task"] as const).map((change): Site => ({
    what: `Tasks and appointments: ${change}`,
    open: async (user) => {
      const app = await openWork({ work: { tasks: [customerTask(1, { title: "Call back" })] } });
      const row = screen.getByRole("heading", { level: 3, name: "Call back" }).closest("li") as HTMLElement;
      await press(user, change, row);
      app.crm.state.work.refuse[change === "Complete" ? "completeTask" : "cancelTask"] = { status: 500, slug: "server-error" };
      return app;
    },
    send: (user) => press(user, change, dialog()),
    failReads: failTasks,
    title: "We could not tell whether this was saved.",
    record: "tasks",
  })),
  {
    what: "Record agreement",
    open: async (user) => {
      const app = await openDetails(user);
      await press(user, "Record agreement", point("(555) 010-0003"));
      app.crm.state.customers.failing[`POST ${customerPath}/consents`] = failure(1);
      return app;
    },
    send: (user) => press(user, "Record their agreement", dialog()),
    failReads: failCustomer,
    title: "We could not tell whether it was recorded.",
    record: "customer's consent",
  },
  {
    what: "Add a phone number",
    open: async (user) => {
      const app = await openDetails(user);
      await press(user, "Add a phone number", section("Phone numbers"));
      await user.type(within(dialog()).getByRole("textbox", { name: /Phone number/ }), "(555) 010-0055");
      app.crm.state.customers.failing[`POST ${customerPath}/phones`] = failure(1);
      return app;
    },
    send: (user) => press(user, "Add", dialog()),
    failReads: failCustomer,
    title: "We could not tell whether the change was saved.",
    record: "customer",
  },
  {
    what: "Remove a phone number",
    open: async (user) => {
      const app = await openDetails(user);
      await press(user, "Remove", point("(555) 010-0002"));
      app.crm.state.customers.failing[`DELETE ${customerPath}/phones/${customer.phones[1]?.id ?? ""}`] = failure(1);
      return app;
    },
    send: (user) => press(user, "Remove", dialog()),
    failReads: failCustomer,
    title: "We could not tell whether the change was saved.",
    record: "customer",
  },
  {
    what: "Clear the bounce",
    open: async (user) => {
      const app = await openDetails(user);
      await press(user, "Clear the bounce", point("customer2@example.com"));
      app.crm.state.customers.failing[`DELETE ${customerPath}/emails/${customer.emails[1]?.id ?? ""}/undeliverable`] = failure(1);
      return app;
    },
    send: (user) => press(user, "Clear the bounce", dialog()),
    failReads: failCustomer,
    title: "We could not tell whether the change was saved.",
    record: "customer",
  },
  {
    what: "Edit profile",
    open: async (user) => {
      const app = await openDetails(user);
      await press(user, "Edit profile", section("Profile"));
      await user.type(within(dialog()).getByRole("textbox", { name: "First name" }), "x");
      app.crm.state.customers.failing[`PATCH ${customerPath}`] = failure(1);
      return app;
    },
    send: (user) => press(user, "Save", dialog()),
    failReads: failCustomer,
    title: "We could not tell whether the profile was saved.",
    record: "customer",
  },
  {
    what: "Not a duplicate",
    open: async (user) => {
      const app = await openDetails(user, customer360(1, { possibleDuplicate: true }));
      app.crm.state.customers.failing[`PATCH ${customerPath}`] = failure(1);
      return app;
    },
    send: (user) => press(user, "Not a duplicate"),
    failReads: failCustomer,
    title: "We could not tell whether the change was saved.",
    record: "customer",
  },
  {
    what: "Reassign lead",
    open: async (user) => {
      const app = await openLeadPage({ stores: [exampleManager], work: { people: { [workspaceStoreId.toLowerCase()]: [me, colleague] } } });
      await press(user, "Reassign", leadPanel());
      await user.selectOptions(within(dialog()).getByRole("combobox", { name: /^Salesperson/ }), colleague.userId);
      refuseLead(app, "assignLead");
      return app;
    },
    send: (user) => press(user, "Save", dialog()),
    failReads: failLead,
    title: "We could not tell whether the lead was assigned.",
    record: "lead",
  },
  {
    what: "Mark as working",
    open: async () => {
      const app = await openLeadPage({ lead: leadDetail({ status: "New" }) });
      refuseLead(app, "changeLeadStatus");
      return app;
    },
    send: (user) => press(user, "Mark as working"),
    failReads: failLead,
    title: "We could not tell whether the status changed.",
    record: "lead",
  },
  {
    what: "Mark as converted",
    open: async (user) => {
      const app = await openLeadPage();
      await press(user, "Mark as converted", leadPanel());
      refuseLead(app, "changeLeadStatus");
      return app;
    },
    send: (user) => press(user, "Mark as converted", dialog()),
    failReads: failLead,
    title: "We could not tell whether the status changed.",
    record: "lead",
  },
  {
    what: "Close this lead",
    open: async (user) => {
      const app = await openLeadPage();
      await press(user, "Close this lead", leadPanel());
      await typeReason(user);
      refuseLead(app, "changeLeadStatus");
      return app;
    },
    send: (user) => press(user, "Close the lead", dialog()),
    failReads: failLead,
    title: "We could not tell whether the lead was closed.",
    record: "lead",
  },
  {
    what: "Close the opportunity",
    open: async (user) => {
      const app = await openLeadPage({ lead: leadDetail({ status: "Lost" }) });
      await press(user, "Close the opportunity", leadPanel());
      await typeReason(user);
      refuseLead(app, "changeOpportunityStage");
      return app;
    },
    send: (user) => press(user, "Close the opportunity", dialog()),
    // The change reads the opportunity itself first: only the reads after the refused change fail.
    failReads: (app) => {
      const refused = app.crm.hold("POST", "/api/opportunities/00000000-0000-4000-800f-000000000001/stage");
      void refused.arrived.then(() => {
        app.crm.state.leads.refuse.getOpportunity = { status: 500, slug: "server-error", times: 9 };
        refused.release();
      });
    },
    title: "We could not tell whether the opportunity was closed.",
    record: "opportunity",
  },
  {
    what: "Move forward",
    open: async () => {
      const app = await openLeadPage();
      refuseLead(app, "changeOpportunityStage");
      return app;
    },
    send: (user) => press(user, "Move", leadPanel()),
    failReads: failOpportunity,
    title: "We could not tell whether the opportunity moved.",
    record: "opportunity",
  },
];

const wasRead = /(was|were) read again/;
const notRead = (record: Site["record"]) => `We could not read the ${record === "customer's consent" ? "customer" : record} again. Check your connection, then reload the page before you try again.`;

afterEach(() => {
  onlineManager.setOnline(true);
});

describe("an unclear outcome says it read again only when a read was answered", () => {
  it.each(sites)("$what: answered", async ({ open, send, title, record }) => {
    const user = userEvent.setup();
    await open(user);
    await send(user);
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(title);
    expect(alert).toHaveTextContent(`The ${record} ${record === "tasks" ? "were" : "was"} read again.`);
  });

  it.each(sites)("$what: offline", async ({ open, send, title, record }) => {
    const user = userEvent.setup();
    await open(user);
    act(() => {
      onlineManager.setOnline(false);
    });
    await send(user);
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(title);
    expect(alert).toHaveTextContent(notRead(record));
    expect(alert).not.toHaveTextContent(wasRead);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it.each(sites)("$what: the read fails", async ({ open, send, failReads, title, record }) => {
    const user = userEvent.setup();
    const app = await open(user);
    failReads(app);
    await send(user);
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(title);
    expect(alert).toHaveTextContent(notRead(record));
    expect(alert).not.toHaveTextContent(wasRead);
  });
});

describe("a Reload of the lead that fails", () => {
  const busy = { status: 500, slug: "server-error", times: 1 };
  const check = async () => {
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("It was not saved.");
    expect(alert).not.toHaveTextContent(wasRead);
    expect(alert).not.toHaveTextContent("We could not tell");
    expect(within(alert).getByRole("button", { name: "Reload" })).toBeInTheDocument();
  };

  it("after a refused close says it was not saved, and Reload is offered", async () => {
    const user = userEvent.setup();
    const app = await openLeadPage();
    await press(user, "Close this lead", leadPanel());
    await typeReason(user);
    app.crm.state.leads.refuse.changeLeadStatus = { status: 409, slug: "invalid-transition" };
    app.crm.state.leads.refuse.getLead = { ...busy };
    await press(user, "Close the lead", dialog());
    await check();
  });

  it("after a refused Mark as converted too", async () => {
    const user = userEvent.setup();
    const app = await openLeadPage();
    await press(user, "Mark as converted", leadPanel());
    app.crm.state.leads.refuse.changeLeadStatus = { status: 409, slug: "invalid-transition" };
    app.crm.state.leads.refuse.getLead = { ...busy };
    await press(user, "Mark as converted", dialog());
    await check();
  });

  it("from the banner of a stale Mark as working too", async () => {
    const user = userEvent.setup();
    const app = await openLeadPage({ lead: leadDetail({ status: "New" }) });
    app.crm.state.leads.refuse.changeLeadStatus = { status: 428, slug: "precondition-required" };
    await press(user, "Mark as working");
    const alert = await screen.findByRole("alert");
    app.crm.state.leads.refuse.getLead = { ...busy };
    await press(user, "Reload", alert);
    await screen.findByText("It was not saved.");
    await check();
  });
});
