import { screen } from "@testing-library/react";
import type { components } from "../api/schema";
import { renderCrmArea, type CrmAreaOptions, type CrmAreaResult } from "./crmArea";
import { crmId, crmStore, crmStoreIds, exampleStore, salespersonCodes } from "./fixtures/crm";
import { consent, customer360, emailPoint, phonePoint, type Customer360 } from "./fixtures/crmCustomers";
import { timelineItem, type SendingTemplate, type TimelineItem } from "./fixtures/crmMessages";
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
    },
  });
  await screen.findByRole("tab", { name: "History" });
  await appSettled();
  return app;
}

export { salespersonCodes };
