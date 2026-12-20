import { screen } from "@testing-library/react";
import type { components } from "../api/schema";
import { renderCrmArea, type CrmAreaOptions, type CrmAreaResult } from "./crmArea";
import { crmId, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "./fixtures/crm";
import { consent, customer360, emailPoint, phonePoint, type Customer360 } from "./fixtures/crmCustomers";
import { timelineItem, type SendingTemplate, type TimelineItem } from "./fixtures/crmMessages";
import type { WorkState } from "./fixtures/crmWork";
import { fakeMe } from "./fakeAccount";
import userEvent from "@testing-library/user-event";
import { appSettled } from "./settled";

/**
 * Test support for the customer workspace (Task 11): a customer with numbers and addresses in each consent state, made-up histories and
 * templates, and the customer page opened on its History tab. Every value is made up: example.com addresses, 555 numbers.
 */
type CustomerLeadView = components["schemas"]["CustomerLeadView"];

export const harbor = crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" });
export const bay = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" });
/** Bay Motors where the person may read but not write leads (a BDC read-only role). */
export const bayReadOnly = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", roles: ["BDC"], permissions: ["customer.read", "lead.read"] });

export const workspaceStoreId = exampleStore.rooftopId;

/** A lead of the customer at `store`. */
export function leadOf(n: number, overrides: Partial<CustomerLeadView> = {}): CustomerLeadView {
  return {
    id: crmId("1a", n),
    rooftopId: workspaceStoreId,
    type: "Sales",
    status: "Working",
    receivedAt: "2026-12-17T15:00:00Z",
    assignedUserId: null,
    duplicateOfLeadId: null,
    assignedUserDisplayName: null,
    ...overrides,
  };
}

/**
 * Customer 1. Phones: (555) 010-0001 Mobile, primary, agreed to texts; (555) 010-0002 Work, asked not to get texts; (555) 010-0003
 * Home, no answer. Emails: customer1@example.com, primary, no answer; customer2@example.com, bounced; customer3@example.com, asked not
 * to get email. One open lead at Example Motors.
 */
export function workspaceCustomer(overrides: Partial<Customer360> = {}): Customer360 {
  return customer360(1, {
    phones: [
      phonePoint(1, { consents: [consent("Sms", "OptIn")] }),
      phonePoint(2, { isPrimary: false, label: "Work", consents: [consent("Sms", "OptOut")] }),
      phonePoint(3, { isPrimary: false, label: "Home" }),
    ],
    emails: [
      emailPoint(1),
      emailPoint(2, { isPrimary: false, label: "Work", undeliverableAt: "2026-12-10T15:00:00Z", undeliverableReason: "hard-bounce" }),
      emailPoint(3, { isPrimary: false, label: "Other", consents: [consent("Email", "OptOut")] }),
    ],
    leads: [leadOf(1)],
    ...overrides,
  });
}

export const workspaceCustomerId = customer360(1).id;

const minutesBefore = (minutes: number) => new Date(Date.parse("2026-12-18T15:00:00Z") - minutes * 60_000).toISOString();

/** A message row `minutes` before 10:00 AM Eastern on 18 Dec 2026. */
export function historyMessage(n: number, minutes: number, overrides: Partial<TimelineItem> = {}): TimelineItem {
  return timelineItem({
    type: "Message",
    id: crmId("e5", n),
    at: minutesBefore(minutes),
    channel: "Sms",
    direction: "Outbound",
    deliveryStatus: "Delivered",
    body: `Made-up message ${String(n)}.`,
    ...overrides,
  });
}

export function historyActivity(n: number, minutes: number, overrides: Partial<TimelineItem> = {}): TimelineItem {
  return timelineItem({ type: "Activity", id: crmId("e6", n), at: minutesBefore(minutes), kind: "Note", ...overrides });
}

/** `count` texts, newest first, a minute apart. */
export function manyMessages(count: number): TimelineItem[] {
  return Array.from({ length: count }, (_, i) => historyMessage(i + 1, i + 1, { body: `Made-up message ${String(i + 1)}.` }));
}

export function template(n: number, overrides: Partial<SendingTemplate> = {}): SendingTemplate {
  return {
    id: crmId("7e", n),
    name: `Template ${String(n)}`,
    channel: "Sms",
    subject: null,
    body: "Hi {{customer.firstName}}, this is {{salesperson.name}} at {{rooftop.name}}.",
    ...overrides,
  };
}

export interface WorkspaceOptions extends CrmAreaOptions {
  customer?: Customer360;
  timeline?: TimelineItem[];
  templates?: Record<string, SendingTemplate[]>;
  /** Tasks, appointments and people (Task 12). */
  work?: Partial<WorkState>;
}

/** The customer page on its History tab, with the history read. */
export async function openWorkspace(options: WorkspaceOptions = {}): Promise<CrmAreaResult> {
  const customer = options.customer ?? workspaceCustomer();
  const app = renderCrmArea(`/crm/customers/${customer.id}`, {
    ...options,
    crm: {
      ...options.crm,
      customers: [customer],
      timeline: { [customer.id]: options.timeline ?? [] },
      templates: options.templates ?? {},
      ...(options.work === undefined ? {} : { work: options.work }),
    },
  });
  await screen.findByRole("tab", { name: "History" });
  await appSettled();
  return app;
}

export { salespersonCodes };

// Task 12: tasks and appointments of the workspace customer.

type TaskItem = components["schemas"]["TaskItem"];
type AppointmentItem = components["schemas"]["AppointmentItem"];

/** Bay Motors in Pacific time, where the person sells (a store in another zone). */
export const bayPacific = crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors", timeZone: "America/Los_Angeles" });
/** A manager at Example Motors (lead.assign there). */
export const exampleManager = crmStore({ ...exampleStore, roles: ["SalesManager"], permissions: [...salespersonCodes, "lead.assign"] });
/** Example Motors where the person may read leads and nothing more. */
export const exampleReadOnly = crmStore({ ...exampleStore, roles: ["BDC"], permissions: ["customer.read", "lead.read"] });
/** A colleague who can be given work. */
export const colleague = { userId: "00000000-0000-4000-8000-0000000000b2", displayName: "Morgan Example" };
export const me = { userId: fakeMe.userId, displayName: fakeMe.displayName };

/** Task `n` of the workspace customer: on the customer alone, the signed-in person's, due 4:00 PM Eastern on 18 Dec 2026. */
export function customerTask(n: number, overrides: Partial<TaskItem> = {}): TaskItem {
  return {
    id: crmId("7c", n),
    title: `Made-up task ${String(n)}`,
    type: "Call",
    priority: "Normal",
    status: "Open",
    dueAt: "2026-12-18T21:00:00Z",
    completedAt: null,
    assignedUserId: me.userId,
    customerId: workspaceCustomerId,
    leadId: null,
    opportunityId: null,
    rowVersion: `AAAAAAAAB${String.fromCharCode(65 + (n % 26))}E=`,
    customerDisplayName: "Jordan Sample",
    assignedUserDisplayName: me.displayName,
    ...overrides,
  };
}

/** Appointment `n` of the workspace customer at Example Motors with the signed-in person, 2:00 to 3:00 PM Eastern on 19 Dec 2026. */
export function customerAppointment(n: number, overrides: Partial<AppointmentItem> = {}): AppointmentItem {
  return {
    id: crmId("ac", n),
    rooftopId: workspaceStoreId,
    customerId: workspaceCustomerId,
    type: "Sales",
    scheduledStart: "2026-12-19T19:00:00Z",
    scheduledEnd: "2026-12-19T20:00:00Z",
    userId: me.userId,
    status: "Scheduled",
    notes: null,
    reminderDueAt: "2026-12-18T19:00:00Z",
    reminderSentAt: null,
    rowVersion: `AAAAAAAAC${String.fromCharCode(65 + (n % 26))}E=`,
    customerDisplayName: "Jordan Sample",
    userDisplayName: me.displayName,
    ...overrides,
  };
}

/** The customer page on its Tasks and appointments tab, with both lists read. */
export async function openWork(options: WorkspaceOptions = {}): Promise<CrmAreaResult> {
  const app = await openWorkspace(options);
  const user = userEvent.setup();
  await user.click(screen.getByRole("tab", { name: "Tasks and appointments" }));
  await appSettled();
  return app;
}

// Task 13: the lead page.
type LeadDetail = components["schemas"]["LeadDetail"];
type OpportunityDetail = components["schemas"]["OpportunityDetail"];

/** The workspace customer's lead 1 at Example Motors (Eastern Time): a Sales lead received 8:00 AM on 18 Dec 2026, Working, mine. */
export function leadDetail(overrides: Partial<LeadDetail> = {}): LeadDetail {
  return {
    id: leadOf(1).id,
    rooftopId: workspaceStoreId,
    customerId: workspaceCustomerId,
    leadSourceId: crmId("5c", 1),
    type: "Sales",
    status: "Working",
    receivedAt: "2026-12-18T13:00:00Z",
    assignedUserId: me.userId,
    bdcUserId: null,
    firstResponseAt: null,
    duplicateOfLeadId: null,
    vehicleOfInterestId: null,
    desiredYear: 2025,
    desiredMake: "Example",
    desiredModel: "Hybrid",
    tradeInDescription: "2016 sedan, 80,000 miles",
    rowVersion: "AAAAAAAAG1E=",
    releasedAt: null,
    customerDisplayName: "Jordan Sample",
    leadSourceName: "Example Cars Online",
    assignedUserDisplayName: me.displayName,
    ...overrides,
  };
}

/** The lead's opportunity, at Contacted, with the lead's salesperson. */
export function opportunityDetail(overrides: Partial<OpportunityDetail> = {}): OpportunityDetail {
  return {
    id: crmId("0f", 1),
    rooftopId: workspaceStoreId,
    customerId: workspaceCustomerId,
    leadId: leadOf(1).id,
    stage: "Contacted",
    salespersonId: me.userId,
    managerId: null,
    expectedCloseDate: null,
    lostReason: null,
    dealId: null,
    closedAt: null,
    rowVersion: "AAAAAAAAG2E=",
    ...overrides,
  };
}

export interface LeadPageOptions extends WorkspaceOptions {
  lead?: LeadDetail;
  /** The lead's opportunities (default: one at Contacted); [] for none. */
  opportunities?: OpportunityDetail[];
}

/** The customer the lead page reads, with the lead's and opportunities' own rows as the customer page lists them. */
export function leadCustomer(lead: LeadDetail, opportunities: OpportunityDetail[], overrides: Partial<Customer360> = {}): Customer360 {
  return workspaceCustomer({
    leads: [
      leadOf(1, {
        id: lead.id,
        rooftopId: lead.rooftopId,
        type: lead.type,
        status: lead.status,
        receivedAt: lead.receivedAt,
        assignedUserId: lead.assignedUserId,
        assignedUserDisplayName: lead.assignedUserDisplayName,
        duplicateOfLeadId: lead.duplicateOfLeadId,
      }),
    ],
    opportunities: opportunities.map((o) => ({
      id: o.id,
      rooftopId: o.rooftopId,
      leadId: o.leadId,
      stage: o.stage,
      salespersonId: o.salespersonId,
      expectedCloseDate: o.expectedCloseDate,
      dealId: o.dealId,
      salespersonDisplayName: o.salespersonId === null ? null : me.displayName,
    })),
    ...overrides,
  });
}

/** The lead page (`/crm/leads/{id}`) with the lead, its customer and opportunities in the fake; waits for the page or its answer. */
export async function openLead(options: LeadPageOptions = {}): Promise<CrmAreaResult> {
  const lead = options.lead ?? leadDetail();
  const opportunities = options.opportunities ?? [opportunityDetail()];
  const customer = options.customer ?? leadCustomer(lead, opportunities);
  const app = renderCrmArea(`/crm/leads/${lead.id}`, {
    ...options,
    crm: {
      ...options.crm,
      customers: [customer],
      timeline: { [customer.id]: options.timeline ?? [] },
      templates: options.templates ?? {},
      ...(options.work === undefined ? {} : { work: options.work }),
      leads: { leads: [lead], opportunities },
    },
  });
  await screen.findByRole("heading", { level: 1 });
  await appSettled();
  return app;
}
