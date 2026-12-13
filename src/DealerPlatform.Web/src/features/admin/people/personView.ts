import { formatDate } from "../../../app/dates";
import { invitationLine, shownName, type Person } from "./peopleModel";
import { administratorWords, personWords } from "./peopleWords";

/** The person's state in words, for the details. */
export function statusWords(person: Person, now: Date): string {
  if (person.invitationWithdrawn) return personWords.withdrawn;
  if (person.state === "Invited") {
    const line = invitationLine(person, now);
    if (line?.expired === true) return personWords.expired;
    return person.invitationExpiresAt === null ? "Invited" : personWords.expires(formatDate(person.invitationExpiresAt));
  }
  return person.state === "Active" ? personWords.active : personWords.deactivated;
}

/** Why the Administrator box cannot be switched off for `person` here, or undefined (U8, explained before the click). */
export function administratorLock(person: Person, rows: readonly Person[]): string | undefined {
  if (!person.isAdministrator) return undefined;
  const activeAdministrators = rows.filter((p) => p.state === "Active" && p.isAdministrator).length;
  if (person.isYou) return activeAdministrators <= 1 ? administratorWords.onlyYou : administratorWords.notYourOwn;
  if (person.state === "Active" && activeAdministrators <= 1) return administratorWords.onlyThem(shownName(person));
  return undefined;
}
