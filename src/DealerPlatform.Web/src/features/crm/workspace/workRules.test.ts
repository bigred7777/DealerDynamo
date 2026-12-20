import { describe, expect, it } from "vitest";
import { canChangeTask, taskStores, zoneOfStore, type TaskRuleContext } from "./workRules";

const me = "00000000-0000-4000-8000-0000000000b1";
const other = "00000000-0000-4000-8000-0000000000b2";
const storeA = "00000000-0000-4000-8000-0000000000a1";
const storeB = "00000000-0000-4000-8000-0000000000a2";
const leadA = "00000000-0000-4000-8000-00000000001a";
const leadB = "00000000-0000-4000-8000-00000000001b";

function context(grants: Record<string, string[]>): TaskRuleContext {
  return {
    userId: me,
    can: (code, store) => (grants[store.toLowerCase()] ?? []).includes(code),
    canAnywhere: (code) => Object.values(grants).some((codes) => codes.includes(code)),
    leads: [
      { id: leadA, rooftopId: storeA },
      { id: leadB, rooftopId: storeB },
    ],
    opportunities: [],
  };
}
const task = (overrides: Partial<Parameters<typeof canChangeTask>[0]>) => ({ status: "Open" as const, assignedUserId: me, leadId: null, opportunityId: null, ...overrides });

describe("canChangeTask", () => {
  it("judges_a_lead_task_by_its_lead_s_store", () => {
    const ctx = context({ [storeA]: ["lead.write"], [storeB]: ["lead.read"] });
    expect(canChangeTask(task({ leadId: leadA }), ctx)).toBe(true);
    expect(canChangeTask(task({ leadId: leadB }), ctx)).toBe(false);
  });

  it("someone_else_s_task_needs_lead_assign_there_too", () => {
    expect(canChangeTask(task({ leadId: leadA, assignedUserId: other }), context({ [storeA]: ["lead.write"] }))).toBe(false);
    expect(canChangeTask(task({ leadId: leadA, assignedUserId: other }), context({ [storeA]: ["lead.write", "lead.assign"] }))).toBe(true);
    expect(canChangeTask(task({ leadId: leadA, assignedUserId: other }), context({ [storeA]: ["lead.write"], [storeB]: ["lead.assign"] }))).toBe(false);
  });

  it("a_customer_only_task_is_judged_anywhere", () => {
    expect(canChangeTask(task({}), context({ [storeB]: ["lead.write"] }))).toBe(true);
    expect(canChangeTask(task({ assignedUserId: other }), context({ [storeB]: ["lead.write"] }))).toBe(false);
    expect(canChangeTask(task({ assignedUserId: other }), context({ [storeB]: ["lead.write"], [storeA]: ["lead.assign"] }))).toBe(true);
    expect(canChangeTask(task({}), context({ [storeB]: ["lead.read"] }))).toBe(false);
  });

  it("a_task_that_is_not_open_or_on_an_unknown_lead_offers_nothing", () => {
    const ctx = context({ [storeA]: ["lead.write", "lead.assign"] });
    expect(canChangeTask(task({ leadId: leadA, status: "Completed" }), ctx)).toBe(false);
    expect(canChangeTask(task({ leadId: "00000000-0000-4000-8000-0000000000ff" }), ctx)).toBe(false);
    expect(taskStores({ leadId: "00000000-0000-4000-8000-0000000000ff", opportunityId: null }, ctx)).toBeUndefined();
  });
});

describe("zoneOfStore", () => {
  it("uses_the_store_s_zone_or_the_viewer_s", () => {
    const stores = [
      { rooftopId: storeA, name: "A", roles: [], permissions: [], timeZone: "America/Los_Angeles" },
      { rooftopId: storeB, name: "B", roles: [], permissions: [], timeZone: "Mars Standard Time" },
    ];
    expect(zoneOfStore(stores, storeA, "America/New_York")).toBe("America/Los_Angeles");
    expect(zoneOfStore(stores, storeB, "America/New_York")).toBe("America/New_York");
    expect(zoneOfStore(stores, "00000000-0000-4000-8000-0000000000a9", "America/New_York")).toBe("America/New_York");
  });
});
