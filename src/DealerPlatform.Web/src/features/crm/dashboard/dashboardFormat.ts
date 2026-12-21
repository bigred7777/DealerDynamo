import type { CrmDashboard } from "../crmTypes";
import { dashboardWords as words } from "./dashboardWords";

/**
 * How the dashboard writes the server's numbers. Nothing is worked out again here: counts, minutes and percentages are shown as the
 * server sent them (it rounds to one decimal). The only arithmetic is the number of answered leads (`leads - noResponse`, the server's
 * own divisor for "within the response time") and hours beside a long time in minutes. A rate whose divisor is 0 is said in words:
 * the server sends 0 for it, which would read as a bad result.
 */
const counts = new Intl.NumberFormat("en-US", { maximumFractionDigits: 1 });

/** "1,234". */
export function formatCount(n: number): string {
  return counts.format(n);
}

/** "86.7%", "40%". */
export function formatPercent(percent: number): string {
  return `${counts.format(percent)}%`;
}

/** "12.5 minutes"; from an hour up, "90 minutes (about 1.5 hours)". */
export function formatMinutes(minutes: number): string {
  const text = words.minutes(counts.format(minutes), minutes);
  if (minutes < 60) return text;
  const hours = Math.round((minutes / 60) * 10) / 10;
  return words.aboutHours(text, counts.format(hours), hours);
}

export type Rate = { kind: "rate"; percent: number; text: string; detail: string } | { kind: "none"; text: string };

/** The three rates: the server's percentage with the counts behind it, or words when there was nothing to divide. */
export function ratesOf(figures: CrmDashboard): { within: Rate; show: Rate; close: Rate } {
  const answered = figures.leads - figures.firstResponse.noResponse;
  const { set, shown, showRatePercent } = figures.appointments;
  return {
    within:
      answered > 0
        ? { kind: "rate", percent: figures.firstResponse.withinSlaPercent, text: formatPercent(figures.firstResponse.withinSlaPercent), detail: words.withinOf(formatCount(answered)) }
        : { kind: "none", text: words.noResponsesYet },
    show:
      set > 0
        ? { kind: "rate", percent: showRatePercent, text: formatPercent(showRatePercent), detail: words.showedOf(formatCount(shown), formatCount(set)) }
        : { kind: "none", text: words.noAppointmentsSet },
    close:
      figures.leads > 0
        ? {
            kind: "rate",
            percent: figures.closeRatePercent,
            text: formatPercent(figures.closeRatePercent),
            detail: words.soldOfLeads(formatCount(figures.sold), formatCount(figures.leads)),
          }
        : { kind: "none", text: words.noLeads },
  };
}

/** A colleague's name as the server sent it; "Name unavailable" for one it could not name (not in the dealership's directory). */
export function personName(displayName: string): string {
  return displayName.trim() === "" ? words.nameUnavailable : displayName;
}
