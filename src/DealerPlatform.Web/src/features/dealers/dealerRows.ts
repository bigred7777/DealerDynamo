import { formatUtcDate, isBeforeUtcDay } from "../../app/dates";
import type { components } from "../../api/schema";
import type { Tone } from "../../ui";
import { dealerPageSize, lastPageOf } from "./dealerListParams";

/**
 * How a dealer list row reads: the account pill, the per-channel figures, and the summary and announcement over the table. Pure
 * functions; "today" is always passed in, so nothing here reads the clock.
 */

export type TenantSummary = components["schemas"]["OpsTenantSummary"];
export type ChannelSummary = components["schemas"]["OpsChannelSummary"];

export interface AccountState {
  text: string;
  tone: Tone;
}

/**
 * The account pill. Trial (info) with its end date: "Trial until 31 Dec 2026", or "Trial ended 3 Dec 2026" (warn) once that day has
 * passed. The trial end is a calendar day carried as the last second of that day in UTC: shown as its UTC date, and compared with the viewer's local
 * `today` (see `app/dates`); the end day itself still counts as running. Active good, Suspended warn, Closed neutral.
 */
export function accountState(row: Pick<TenantSummary, "status" | "trialEndsAt">, today: Date): AccountState {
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

/** A channel's figure: "3 of 5 live", "Not started" when none of its stores is live, "No stores" when it has none. */
export function channelText(channel: ChannelSummary): string {
  if (channel.rooftops === 0) return "No stores";
  if (channel.liveRooftops === 0) return "Not started";
  return `${String(channel.liveRooftops)} of ${String(channel.rooftops)} live`;
}

/** "Showing 51 to 100 of 132" for `page` (1-based) of `total` dealers (at least one). */
export function showingText(page: number, total: number): string {
  const first = (page - 1) * dealerPageSize + 1;
  const last = Math.min(page * dealerPageSize, total);
  return `Showing ${String(first)} to ${String(last)} of ${String(total)}`;
}

/** What the polite live region says when results arrive: "132 dealers, page 2 of 3", "1 dealer", "No dealers match". */
export function resultsAnnouncement(page: number, total: number): string {
  if (total === 0) return "No dealers match";
  const count = total === 1 ? "1 dealer" : `${String(total)} dealers`;
  const pages = lastPageOf(total);
  return pages > 1 ? `${count}, page ${String(page)} of ${String(pages)}` : count;
}
