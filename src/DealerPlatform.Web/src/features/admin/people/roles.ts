import type { AdminReadData } from "../area/useAdminQuery";
import type { Person } from "./peopleModel";

export type PeopleOptions = AdminReadData<"/api/admin/people/options">;
export type StoreOption = PeopleOptions["stores"][number];
export type RoleOption = PeopleOptions["roles"][number];

/** The roles chosen at each store: store id (as the options give it) to role ids, in the options' role order. */
export type Assignments = Readonly<Record<string, readonly string[]>>;

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/**
 * A person's roles as the form holds them: only the options' stores and roles, ids as the options spell them. Roles the options do not
 * list are left out here; the server leaves them as they are.
 */
export function assignmentsOf(stores: Person["stores"], options: PeopleOptions): Assignments {
  const result: Record<string, string[]> = {};
  for (const store of options.stores) {
    const held = stores.find((s) => same(s.rooftopId, store.id))?.roleIds ?? [];
    const roles = options.roles.filter((role) => held.some((id) => same(id, role.id))).map((role) => role.id);
    if (roles.length > 0) result[store.id] = roles;
  }
  return result;
}

/** Turns one role on or off at one store, keeping the options' role order. */
export function toggleRole(value: Assignments, storeId: string, roleId: string, on: boolean, options: PeopleOptions): Assignments {
  const current = value[storeId] ?? [];
  const wanted = on ? [...current, roleId] : current.filter((id) => id !== roleId);
  const ordered = options.roles.map((r) => r.id).filter((id) => wanted.includes(id));
  const others = Object.entries(value).filter(([id]) => id !== storeId);
  return Object.fromEntries(ordered.length === 0 ? others : [...others, [storeId, ordered]]);
}

/** Whether any role is chosen anywhere (U3: with Administrator off, at least one is needed). */
export function hasAnyRole(value: Assignments): boolean {
  return Object.values(value).some((roles) => roles.length > 0);
}

/** The request's assignments: each store with at least one role, in the options' store order. */
export function assignmentsBody(value: Assignments, options: PeopleOptions): { rooftopId: string; roleIds: string[] }[] {
  return options.stores.flatMap((store) => {
    const roles = value[store.id] ?? [];
    return roles.length === 0 ? [] : [{ rooftopId: store.id, roleIds: [...roles] }];
  });
}

/** Whether two choices hold the same roles at the same stores. */
export function sameAssignments(a: Assignments, b: Assignments): boolean {
  const keys = new Set([...Object.keys(a), ...Object.keys(b)]);
  return [...keys].every((key) => {
    const x = a[key] ?? [];
    const y = b[key] ?? [];
    return x.length === y.length && x.every((id) => y.includes(id));
  });
}

/** "A", "A and B", "A, B and C". */
export function listWords(items: readonly string[]): string {
  if (items.length <= 1) return items[0] ?? "";
  return `${items.slice(0, -1).join(", ")} and ${items.at(-1) ?? ""}`;
}

/** A person's roles at one store, by name in the options' order, and how many of their role ids the options do not list. */
export function rolesAt(person: Pick<Person, "stores">, storeId: string, options: PeopleOptions): { names: string[]; unknown: number } {
  const held = person.stores.find((s) => same(s.rooftopId, storeId))?.roleIds ?? [];
  const names = options.roles.filter((role) => held.some((id) => same(id, role.id))).map((role) => role.name);
  return { names, unknown: held.filter((id) => !options.roles.some((role) => same(role.id, id))).length };
}
