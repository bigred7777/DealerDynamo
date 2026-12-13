/**
 * What the invite page hands the People list through router state after an invitation: which notice to show and the new person's id. Never
 * a name or an address: the list names the person from its own read.
 */
export type PeopleNoticeKind = "invited" | "invitedNotSent";

export interface PeopleNoticeState {
  peopleNotice: PeopleNoticeKind;
  personId: string;
}

export function peopleNoticeState(kind: PeopleNoticeKind, personId: string): PeopleNoticeState {
  return { peopleNotice: kind, personId };
}

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The notice `state` asks for, or undefined for anything else (another page's state, a malformed id). */
export function readPeopleNotice(state: unknown): PeopleNoticeState | undefined {
  if (typeof state !== "object" || state === null) return undefined;
  const value = state as Partial<Record<keyof PeopleNoticeState, unknown>>;
  if (value.peopleNotice !== "invited" && value.peopleNotice !== "invitedNotSent") return undefined;
  if (typeof value.personId !== "string" || !uuid.test(value.personId)) return undefined;
  return { peopleNotice: value.peopleNotice, personId: value.personId };
}
