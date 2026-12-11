import type { components } from "../api/schema";
import type { Tone } from "../ui";
import { formatUtcDate, isBeforeUtcDay } from "./dates";

/**
 * A dealer's account state in words and a tone, shared by the staff console (the dealer list and a dealer's header) and the dealer
 * administration area (its overview words are a thin layer over this). Pure; "today" is always passed in.
 */

/** The account statuses, as every API view of a dealer carries them. */
export type AccountStatus = components["schemas"]["AdminOverviewView"]["status"];

export interface AccountState {
  text: string;
  tone: Tone;
}

/**
 * The account pill. Trial (info) with its end date: "Trial until 31 Dec 2026", or "Trial ended 3 Dec 2026" (warn) once that day has
 * passed. The trial end is a calendar day carried as the last second of that day in UTC: shown as its UTC date, and compared with
 * the viewer's local `today` (see `app/dates`); the end day itself still counts as running. Active good, Suspended warn, Closed
 * neutral.
 */
export function accountState(row: { status: AccountStatus; trialEndsAt: string | null }, today: Date): AccountState {
  switch (row.status) {
    case "Trial": {
      if (row.trialEndsAt === null) {
        return { text: "Trial", tone: "info" };
      }
      const date = formatUtcDate(row.trialEndsAt);
      return isBeforeUtcDay(row.trialEndsAt, today)
        ? { text: `Trial ended ${date}`, tone: "warn" }
        : { text: `Trial until ${date}`, tone: "info" };
    }
    case "Active":
      return { text: "Active", tone: "good" };
    case "Suspended":
      return { text: "Suspended", tone: "warn" };
    case "Closed":
      return { text: "Closed", tone: "neutral" };
  }
}
