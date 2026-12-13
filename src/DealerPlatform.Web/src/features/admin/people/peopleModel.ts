import { formatDate } from "../../../app/dates";
import type { AdminReadData } from "../area/useAdminQuery";

/** One person of the dealership, as `GET /api/admin/people` lists them. */
export type Person = AdminReadData<"/api/admin/people">[number];
export type PersonState = Person["state"];

/** The groups in the order the page shows them (U14). */
export const groupOrder: readonly PersonState[] = ["Active", "Invited", "Deactivated"];

export interface PeopleGroup {
  state: PersonState;
  /** The group's people, sorted (`sortPeople`), filtered. */
  people: Person[];
}

const collator = new Intl.Collator(undefined, {
  sensitivity: "base",
  numeric: true,
});
const ordinal = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

/** By name (ignoring case and accents, numbers in number order), then by address, then by id: the same order on every read. */
export function sortPeople(rows: readonly Person[]): Person[] {
  return [...rows].sort(
    (a, b) =>
      collator.compare(a.displayName, b.displayName) ||
      ordinal(a.displayName, b.displayName) ||
      ordinal(a.email, b.email) ||
      ordinal(a.id, b.id),
  );
}

/** Whether `person`'s name or address holds `filter` (ignoring case and surrounding spaces). A blank filter matches everyone. */
export function matchesFilter(person: Person, filter: string): boolean {
  const wanted = filter.trim().toLowerCase();
  if (wanted === "") return true;
  return person.displayName.toLowerCase().includes(wanted) || person.email.toLowerCase().includes(wanted);
}

/**
 * The groups to show for `filter`: Active, Invited, Deactivated, each sorted. Without a filter, Active is always there and an empty
 * Invited or Deactivated group is left out; while filtering, every group with no match is left out.
 */
export function groupPeople(rows: readonly Person[], filter: string): PeopleGroup[] {
  const filtering = filter.trim() !== "";
  const sorted = sortPeople(rows).filter((person) => matchesFilter(person, filter));
  return groupOrder
    .map((state) => ({
      state,
      people: sorted.filter((person) => person.state === state),
    }))
    .filter((group) => group.people.length > 0 || (!filtering && group.state === "Active"));
}

/** The line said while filtering. */
export function matchesText(count: number): string {
  if (count === 0) return "No one matches";
  return count === 1 ? "1 person matches" : `${String(count)} people match`;
}

export interface InvitationLine {
  text: string;
  /** Shown as a warning: the link no longer works. */
  expired: boolean;
}

/**
 * The invitation's line for a person: "Invitation withdrawn" for a withdrawn invitation (whatever else is sent); for an Invited person,
 * "Invitation expires 20 Dec 2026" (the viewer's local day) or, at or after its end by `now`, "Invitation expired". Otherwise none.
 */
export function invitationLine(person: Person, now: Date): InvitationLine | undefined {
  if (person.invitationWithdrawn) return { text: "Invitation withdrawn", expired: false };
  if (person.state !== "Invited" || person.invitationExpiresAt === null) return undefined;
  const ends = Date.parse(person.invitationExpiresAt);
  if (Number.isNaN(ends)) return undefined;
  if (ends <= now.getTime()) return { text: "Invitation expired", expired: true };
  return {
    text: `Invitation expires ${formatDate(person.invitationExpiresAt)}`,
    expired: false,
  };
}
