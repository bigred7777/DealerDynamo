import type { components } from "../../api/schema";
import { fakeRooftopId, fakeServerNow } from "./tenants";

export type AdminPerson = components["schemas"]["AdminPersonView"];
export type AdminPersonStore = components["schemas"]["AdminPersonStoreView"];
export type AdminPeopleOptions = components["schemas"]["AdminPeopleOptionsView"];
export type AdminRoleOption = components["schemas"]["AdminRoleOptionView"];
export type PersonState = AdminPerson["state"];

/**
 * A stored person, as the fake keeps them: the list's shape without `isYou`, which the fake works out for each caller (the person whose
 * id is the fake's `youId`, and only when a dealership administrator asks; staff viewing as the dealer are nobody on the list).
 */
export type PersonFixture = Omit<AdminPerson, "isYou">;

/** A made-up person (user) id. */
export function fakePersonId(n: number): string {
  return `00000000-0000-4000-8000-0000000f${n.toString(16).padStart(4, "0")}`;
}

/** A made-up role id. */
export function fakeRoleId(n: number): string {
  return `00000000-0000-4000-8000-0000000e${(0xf000 + n).toString(16)}`;
}

/**
 * The nine roles an administrator assigns per store, in template order, with the server's sentences (`PeopleRoles.Descriptions`; Group
 * Admin is the Administrator switch and is never listed). The ids are made up.
 */
export const peopleRoles: readonly AdminRoleOption[] = [
  ["Salesperson", "Works with customers and leads, books appointments and writes deals."],
  ["BDC Agent", "Follows up leads and customers and books appointments."],
  ["Sales Manager", "Runs sales: assigns leads, desks and books deals, prices vehicles and sees reports."],
  ["F&I Manager", "Books deals, pulls credit and sells finance and protection products."],
  ["Service Advisor", "Opens and closes repair orders and books service appointments."],
  ["Technician", "Sees repair orders and records their work on them."],
  ["Parts Counter", "Sells parts and keeps parts stock up to date."],
  ["Office", "Keeps the books: posts entries, closes periods and sees reports."],
  ["General Manager", "Can do everything at the store except dealership administration."],
].map(([name, description], i) => ({
  id: fakeRoleId(i + 1),
  name: name ?? "",
  description: description ?? "",
}));

/** The id of a role of `peopleRoles` by name ("Salesperson"). Throws for a name not on the list. */
export function roleId(name: string): string {
  const role = peopleRoles.find((r) => r.name === name);
  if (role === undefined) throw new Error(`No role named ${name}.`);
  return role.id;
}

/** Roles at one store, by role name: `atStore(fakeRooftopId(1), "Salesperson")`. */
export function atStore(rooftopId: string, ...roleNames: string[]): AdminPersonStore {
  return { rooftopId, roleIds: roleNames.map(roleId) };
}

const base = (n: number, state: PersonState, overrides: Partial<PersonFixture>): PersonFixture => ({
  id: fakePersonId(n),
  displayName: `Example Person ${String(n)}`,
  email: `person${String(n)}@example.com`,
  state,
  isAdministrator: false,
  invitationExpiresAt: null,
  invitationWithdrawn: false,
  stores: [atStore(fakeRooftopId(1), "Salesperson")],
  ...overrides,
});

/** An Active person (a Salesperson at the first store unless overridden). */
export function activePerson(n: number, overrides: Partial<PersonFixture> = {}): PersonFixture {
  return base(n, "Active", overrides);
}

/** An Invited person whose invitation ends at `expiresAt` (default seven days after `fakeServerNow`); a past one is kept, as on the server. */
export function invitedPerson(n: number, overrides: Partial<PersonFixture> = {}): PersonFixture {
  const expiresAt = new Date(fakeServerNow.getTime() + 7 * 24 * 60 * 60_000).toISOString();
  return base(n, "Invited", { invitationExpiresAt: expiresAt, ...overrides });
}

/** A person whose invitation was withdrawn before they joined: Deactivated, `invitationWithdrawn`, no expiry. */
export function withdrawnPerson(n: number, overrides: Partial<PersonFixture> = {}): PersonFixture {
  return base(n, "Deactivated", { invitationWithdrawn: true, ...overrides });
}

/** A person who joined and was then deactivated. */
export function deactivatedPerson(n: number, overrides: Partial<PersonFixture> = {}): PersonFixture {
  return base(n, "Deactivated", overrides);
}

/** The fake's default person: the dealership's one administrator, "Dana Example", Active, with no store roles (Group Admin is not listed). */
export const defaultAdministrator: PersonFixture = activePerson(1, {
  displayName: "Dana Example",
  email: "dana.example@example.com",
  isAdministrator: true,
  stores: [],
});

export interface FakePeopleOptions {
  /** The stored people, answered in this order (the server answers by name; the page sorts whatever it gets). Default `[defaultAdministrator]`. */
  people?: PersonFixture[];
  /** Who the signed-in dealership administrator is. Default `fakePersonId(1)`. */
  youId?: string;
}

/**
 * The people of the fake's dealership, for `fakeAdminServer({ people })`, which answers `GET /api/admin/people` and
 * `GET /api/admin/people/options` from it through its own pipeline (caller, impersonation, sessions, recorded requests). Reads only: the
 * People writes are added with the screens that use them (user management Task 5). The mutators stand for changes made elsewhere.
 */
export interface FakePeople {
  /** The stored people, as given or changed. */
  people: () => readonly PersonFixture[];
  youId: string;
  /** The list as the server answers it: `isYou` only for `youId`, and only when `dealerAdmin` (a dealership administrator) asks. */
  list: (dealerAdmin: boolean) => AdminPerson[];
  /** The options as the server answers them: every store by name then id, and the nine roles in template order. */
  options: (rooftops: readonly { rooftopId: string; name: string }[]) => AdminPeopleOptions;
  /** Replaces the stored people. */
  setPeople: (rows: PersonFixture[]) => void;
  /** Changes one stored person, as another administrator would. Throws for an unknown id. */
  updatePerson: (id: string, changes: Partial<Omit<PersonFixture, "id">>) => void;
}

const ordinal = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

export function fakePeople(options: FakePeopleOptions = {}): FakePeople {
  let rows: PersonFixture[] = [...(options.people ?? [defaultAdministrator])];
  const youId = options.youId ?? fakePersonId(1);
  return {
    people: () => rows,
    youId,
    list: (dealerAdmin) =>
      rows.map((row) => ({
        ...row,
        isYou: dealerAdmin && same(row.id, youId),
      })),
    options: (rooftops) => ({
      stores: [...rooftops]
        .sort((a, b) => ordinal(a.name, b.name) || ordinal(a.rooftopId.toLowerCase(), b.rooftopId.toLowerCase()))
        .map((r) => ({ id: r.rooftopId, name: r.name })),
      roles: [...peopleRoles],
    }),
    setPeople: (next) => {
      rows = [...next];
    },
    updatePerson: (id, changes) => {
      if (!rows.some((row) => same(row.id, id))) throw new Error(`No person ${id}.`);
      rows = rows.map((row) => (same(row.id, id) ? { ...row, ...changes } : row));
    },
  };
}
