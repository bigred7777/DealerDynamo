import { accountState, type AccountState } from "../../app/accountState";
import { formatUtcDate } from "../../app/dates";
import type { AdminOverview } from "./area/useAdminOverview";

/**
 * The overview's words, in the dealer's voice: a thin layer over the staff console's `accountState` (the same status, trial date and
 * tone, read by the trial end's UTC date), plus a sentence for the dealer. Pure; "today" is passed in.
 */

export interface OverviewStatus extends AccountState {
  /** One sentence for the dealer about their account. */
  sentence: string;
}

export function overviewStatus(overview: Pick<AdminOverview, "status" | "trialEndsAt">, today: Date): OverviewStatus {
  const state = accountState(overview, today);
  switch (overview.status) {
    case "Trial": {
      if (overview.trialEndsAt === null) return { ...state, sentence: "You are on a trial." };
      const day = formatUtcDate(overview.trialEndsAt);
      return { ...state, sentence: state.tone === "warn" ? `Your trial ended on ${day}.` : `Your trial runs until ${day}.` };
    }
    case "Active":
      return { ...state, sentence: "Your account is active." };
    case "Suspended":
      return { ...state, sentence: "Your account is suspended. Contact DealerDynamo to find out more." };
    case "Closed":
      return { ...state, sentence: "Your account is closed." };
  }
}

type Channel = AdminOverview["channels"][number];

/** "Texting" or "Email". */
export function channelName(channel: Channel["channel"]): string {
  return channel === "Sms" ? "Texting" : "Email";
}

/** Who runs the channel's provider account. */
export function accountModeText(mode: Channel["accountMode"]): string {
  return mode === "Managed" ? "Managed by DealerDynamo" : "Your own account";
}

/**
 * Whether the channel is live. The server says live only when it is live at every store, so with more than one store "not live"
 * means "not at every store yet". With no stores: "No stores yet".
 */
export function liveText(live: boolean, stores: number): string {
  if (stores === 0) return "No stores yet";
  if (live) return "Live";
  return stores > 1 ? "Not live at every store yet" : "Not live yet";
}
