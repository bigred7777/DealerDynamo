import type { AppointmentItem, CustomerLeadView, CustomerOpportunityView, MeRooftop, TaskItem } from "../crmTypes";
import { isKnownZone, storeDayAndTime, storeDayRange } from "../crmTime";

const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();

/** What a task rule needs to know about the person. */
export interface TaskRuleContext {
  userId: string;
  /** `code` at the store `storeId`. */
  can: (code: string, storeId: string) => boolean;
  /** `code` at any store. */
  canAnywhere: (code: string) => boolean;
  /** The customer's leads and opportunities the person may see (they carry the stores tasks belong to). */
  leads: readonly Pick<CustomerLeadView, "id" | "rooftopId">[];
  opportunities: readonly Pick<CustomerOpportunityView, "id" | "rooftopId">[];
}

/**
 * The stores a task belongs to, as the server decides (TaskService): its lead's and its opportunity's; none for a task on the customer
 * alone. Undefined when a linked lead or opportunity is not one the page knows (then nothing is offered).
 */
export function taskStores(task: Pick<TaskItem, "leadId" | "opportunityId">, ctx: Pick<TaskRuleContext, "leads" | "opportunities">): string[] | undefined {
  const stores: string[] = [];
  if (task.leadId !== null) {
    const lead = ctx.leads.find((l) => same(l.id, task.leadId));
    if (lead === undefined) return undefined;
    stores.push(lead.rooftopId);
  }
  if (task.opportunityId !== null) {
    const opportunity = ctx.opportunities.find((o) => same(o.id, task.opportunityId));
    if (opportunity === undefined) return undefined;
    stores.push(opportunity.rooftopId);
  }
  return stores;
}

/**
 * Whether the person may complete or cancel `task` (the server's rule, so nothing offered answers 403 or 404): an Open task; at the
 * task's own stores `lead.write`, and `lead.assign` too when it is someone else's. A task on the customer alone has no store: your own
 * needs `lead.write` at some store, someone else's `lead.assign` at some store as well.
 */
export function canChangeTask(task: Pick<TaskItem, "status" | "assignedUserId" | "leadId" | "opportunityId">, ctx: TaskRuleContext): boolean {
  if (task.status !== "Open") return false;
  const own = same(task.assignedUserId, ctx.userId);
  const stores = taskStores(task, ctx);
  if (stores === undefined) return false;
  if (stores.length === 0) return ctx.canAnywhere("lead.write") && (own || ctx.canAnywhere("lead.assign"));
  return stores.every((store) => ctx.can("lead.write", store) && (own || ctx.can("lead.assign", store)));
}

/** The zone a store's times are shown in: its own when this browser knows it, else the viewer's. */
export function zoneOfStore(stores: readonly MeRooftop[], storeId: string, viewerZone: string): string {
  const store = stores.find((s) => same(s.rooftopId, storeId));
  return store !== undefined && isKnownZone(store.timeZone) ? store.timeZone : viewerZone;
}

/** The lengths offered for an appointment, in minutes (the server allows up to 8 hours). */
export const appointmentLengths = [15, 30, 45, 60, 90, 120, 180, 240, 480] as const;

/**
 * Whether each asked change is allowed now by its time (Task 15 m1; Task 16 review I1: one rule for the row's buttons and the held
 * dialog): No-show only once the appointment has started; Showed from the start of its day on the store's clock (an early arrival);
 * Cancel at any time. The server has no time rule, so the web keeps this one everywhere it offers the change.
 */
export function timelyChanges(appointment: Pick<AppointmentItem, "scheduledStart">, zone: string, at: number): Record<"Showed" | "NoShow" | "Cancelled", boolean> {
  const startDay = storeDayAndTime(appointment.scheduledStart, zone)?.day;
  const dayStart = startDay === undefined ? Number.NaN : Date.parse(storeDayRange(startDay, zone).from);
  return {
    Showed: at >= dayStart,
    NoShow: at >= Date.parse(appointment.scheduledStart),
    Cancelled: true,
  };
}
