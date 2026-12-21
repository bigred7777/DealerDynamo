import { describe, expect, it } from "vitest";
import type { components } from "../api/schema";
import { fakeMe } from "../test/fakeAccount";
import { can, crmAccessOf, crmStores, defaultStore, storesWith } from "./crmAccess";

type Store = components["schemas"]["MeRooftop"];

const store = (id: string, name: string, permissions: string[]): Store => ({
  rooftopId: `00000000-0000-4000-8000-0000000000${id}`,
  name,
  roles: [],
  permissions,
  timeZone: "America/New_York",
});
const me = (...rooftops: Store[]) => ({ ...fakeMe, rooftops });

describe("crmAccess", () => {
  it("Full_with_lead_read_somewhere", () => {
    expect(crmAccessOf(me(store("d1", "Harbor Motors", ["customer.read"]), store("d2", "Bay Motors", ["lead.read"])))).toBe("full");
  });

  it("Customers_with_customer_read_only", () => {
    expect(crmAccessOf(me(store("d1", "Harbor Motors", ["customer.read", "report.read"])))).toBe("customers");
  });

  it("None_without_either", () => {
    expect(crmAccessOf(me(store("d1", "Harbor Motors", ["report.read", "deal.read"])))).toBe("none");
    expect(crmAccessOf(fakeMe)).toBe("none");
    expect(crmAccessOf(me())).toBe("none");
  });

  it("Can_is_per_store", () => {
    const a = store("d1", "Harbor Motors", ["lead.read", "lead.write"]);
    const b = store("d2", "Bay Motors", ["customer.read"]);
    const person = me(a, b);
    expect(can(person, "lead.write", a.rooftopId)).toBe(true);
    expect(can(person, "lead.write", a.rooftopId.toUpperCase())).toBe(true);
    expect(can(person, "lead.write", b.rooftopId)).toBe(false);
    expect(can(person, "customer.read", b.rooftopId)).toBe(true);
    expect(can(person, "lead.read", "00000000-0000-4000-8000-0000000000ff")).toBe(false);
  });

  it("Default_store_is_first_by_name_with_lead_read_else_customer_read", () => {
    const zed = store("d1", "Zed Motors", ["lead.read"]);
    const bay = store("d2", "Bay Motors", ["customer.read"]);
    const harbor = store("d3", "Harbor Motors", ["lead.read"]);
    const other = store("d4", "Able Motors", ["report.read"]);
    expect(defaultStore(me(zed, bay, harbor, other))?.name).toBe("Harbor Motors");
    expect(defaultStore(me(bay, other))?.name).toBe("Bay Motors");
    expect(defaultStore(me(other))).toBeUndefined();
    expect(crmStores(me(zed, bay, harbor, other)).map((s) => s.name)).toEqual(["Bay Motors", "Harbor Motors", "Zed Motors"]);
    expect(storesWith(me(zed, bay, harbor), "lead.read").map((s) => s.name)).toEqual(["Harbor Motors", "Zed Motors"]);
  });
});
