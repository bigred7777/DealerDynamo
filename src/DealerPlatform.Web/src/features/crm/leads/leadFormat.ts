/** Formatting for the lead's facts (kept apart from the component, which may export only components). */
import type { LeadDetail } from "../crmTypes";
import { leadWords } from "./leadWords";

const words = leadWords;
const minute = 60_000;

/** "after 12 minutes", "after 1 hour 5 minutes", "after 2 days": how long the first response took (a gap below a minute, or negative, reads "less than a minute"). */
export function responseAfter(from: string, at: string): string {
  const gap = Date.parse(at) - Date.parse(from);
  if (Number.isNaN(gap) || gap < minute) return words.after.lessThanMinute;
  const minutes = Math.floor(gap / minute);
  if (minutes < 60) return words.after.minutes(minutes);
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return words.after.hoursMinutes(hours, minutes % 60);
  return words.after.days(Math.floor(hours / 24));
}

/** "2025 Example Hybrid" from the parts the lead has; "" when it has none. */
export function vehicleOf(lead: Pick<LeadDetail, "desiredYear" | "desiredMake" | "desiredModel">): string {
  return [lead.desiredYear === null ? null : String(lead.desiredYear), lead.desiredMake, lead.desiredModel]
    .filter((part): part is string => part !== null && part.trim() !== "")
    .join(" ");
}

