import type { components } from "../../api/schema";
import { dealerPageSize, lastPageOf } from "./dealerListParams";

/**
 * How a dealer list row reads: the per-channel figures, and the summary and announcement over the table (the account pill is
 * `accountState` in `app/accountState`). Pure functions; "today" is always passed in, so nothing here reads the clock.
 */

export type TenantSummary = components["schemas"]["OpsTenantSummary"];
export type ChannelSummary = components["schemas"]["OpsChannelSummary"];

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
