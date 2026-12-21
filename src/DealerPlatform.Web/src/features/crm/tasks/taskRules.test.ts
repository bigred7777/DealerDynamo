import { describe, expect, it } from "vitest";
import type { MeRooftop, TaskItem } from "../crmTypes";
import { actionsAt, actionsWithoutStore, possibleStores, type TaskPerson } from "./taskRules";

const me = "00000000-0000-4000-80b0-000000000001";
const morgan = "00000000-0000-4000-80b0-000000000002";
const salesperson = ["appointment.write", "customer.read", "customer.write", "lead.read", "lead.write"];
const manager = [...salesperson, "lead.assign", "report.read"];
const store = (id: string, permissions: string[]): MeRooftop => ({ rooftopId: id, name: `Store ${id.slice(-1)}`, roles: [], permissions, timeZone: "America/New_York" });
const a = "00000000-0000-4000-80d0-00000000000a";
const b = "00000000-0000-4000-80d0-00000000000b";

function person(stores: MeRooftop[]): TaskPerson {
  return {
    userId: me,
    stores,
    can: (code, storeId) => stores.some((s) => s.rooftopId === storeId && s.permissions.includes(code)),
    canAnywhere: (code) => stores.some((s) => s.permissions.includes(code)),
  };
}

const task = (overrides: Partial<TaskItem> = {}): TaskItem => ({
  id: "00000000-0000-4000-87d0-000000000001",
  title: "Made-up task",
  type: "Call",
  priority: "Normal",
  status: "Open",
  dueAt: null,
  completedAt: null,
  assignedUserId: me,
  customerId: "00000000-0000-4000-80c5-000000000001",
  leadId: "00000000-0000-4000-81ea-000000000001",
  opportunityId: null,
  rowVersion: "AAAAAAAAAAE=",
  customerDisplayName: "Jordan Sample",
  assignedUserDisplayName: null,
  ...overrides,
});

describe("taskRules", () => {
  it("A salesperson at one store, or with the same role everywhere, needs no store read", () => {
    expect(actionsWithoutStore(task(), person([store(a, salesperson)]))).toEqual({ change: true, reassign: false });
    expect(actionsWithoutStore(task(), person([store(a, salesperson), store(b, salesperson)]))).toEqual({ change: true, reassign: false });
    expect(actionsWithoutStore(task(), person([store(a, manager), store(b, manager)]))).toEqual({ change: true, reassign: true });
  });

  it("Salesperson at A and read-only at B: my lead task depends on its store, so it is read", () => {
    const p = person([store(a, salesperson), store(b, ["customer.read", "lead.read"])]);
    expect(possibleStores(task(), p)).toEqual([a, b]);
    expect(actionsWithoutStore(task(), p)).toBeUndefined();
    expect(actionsAt(task(), [a], p)).toEqual({ change: true, reassign: false });
    expect(actionsAt(task(), [b], p)).toEqual({ change: false, reassign: false });
  });

  it("Someone else's lead task is visible only where I assign, so it is reassignable without a read", () => {
    const p = person([store(a, manager), store(b, salesperson)]);
    const theirs = task({ assignedUserId: morgan });
    expect(possibleStores(theirs, p)).toEqual([a]);
    expect(actionsWithoutStore(theirs, p)).toEqual({ change: true, reassign: true });
    // My own task could be at A (assign) or B (no assign): Reassign depends on the store.
    expect(actionsWithoutStore(task(), p)).toBeUndefined();
  });

  it("A task on the customer alone is judged anywhere: mine needs lead.write somewhere, someone else's lead.assign too", () => {
    const onCustomer = task({ leadId: null });
    expect(actionsWithoutStore(onCustomer, person([store(a, ["customer.read", "lead.read"]), store(b, salesperson)]))).toEqual({ change: true, reassign: false });
    expect(actionsWithoutStore({ ...onCustomer, assignedUserId: morgan }, person([store(a, salesperson), store(b, manager)]))).toEqual({ change: true, reassign: true });
    expect(actionsWithoutStore(onCustomer, person([store(a, ["customer.read", "lead.read"])]))).toEqual({ change: false, reassign: false });
  });

  it("An opportunity task, and one with both links, is judged at every store it has", () => {
    const p = person([store(a, manager), store(b, salesperson)]);
    const both = task({ opportunityId: "00000000-0000-4000-80f0-000000000001" });
    expect(actionsAt(both, [a, b], p)).toEqual({ change: true, reassign: false });
    expect(actionsAt(both, [a, a], p)).toEqual({ change: true, reassign: true });
  });

  it("Nothing is offered on a done task", () => {
    const p = person([store(a, manager)]);
    expect(actionsWithoutStore(task({ status: "Completed" }), p)).toEqual({ change: false, reassign: false });
    expect(actionsAt(task({ status: "Cancelled" }), [a], p)).toEqual({ change: false, reassign: false });
  });
});
