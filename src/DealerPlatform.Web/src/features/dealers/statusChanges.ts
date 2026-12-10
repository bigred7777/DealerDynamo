import { z } from "zod";
import { isFutureUtcDay } from "../../app/dates";
import type { components } from "../../api/schema";

/**
 * Changing a dealer's account status: which changes are offered, what each one says, and the dialog's rules. Pure; "now" is passed
 * in. The words follow the staff guide (docs/operations/admin-console.md, sections 1 and 2).
 *
 * The server (OpsEndpoints.SetStatusAsync, platform.usp_SetTenantStatus) allows any change, the same status included, except from
 * Closed (409 `tenant-closed`). Setting Trial again is how a trial end date is changed or removed; setting Active again restarts
 * the release of held leads (the guide's remedy when they do not appear).
 */

export type TenantStatus = components["schemas"]["OpsTenantDetail"]["status"];

/** The longest reason the server takes, after trimming (OpsEndpoints.MaxReasonLength). */
export const maxReasonLength = 500;

export interface StatusChange {
  /** The status the dealer is given. */
  target: TenantStatus;
  /** The menu item's words. */
  label: string;
}

/** The changes the "Change status" menu offers from `status`, in menu order (Close last). None for a Closed dealer. */
export function statusChangesFrom(status: TenantStatus): StatusChange[] {
  switch (status) {
    case "Active":
      return [
        { target: "Suspended", label: "Suspend" },
        { target: "Trial", label: "Set to trial" },
        { target: "Active", label: "Set to Active again" },
        { target: "Closed", label: "Close" },
      ];
    case "Trial":
      return [
        { target: "Active", label: "Make active" },
        { target: "Trial", label: "Change trial end date" },
        { target: "Suspended", label: "Suspend" },
        { target: "Closed", label: "Close" },
      ];
    case "Suspended":
      return [
        { target: "Active", label: "Reactivate" },
        { target: "Trial", label: "Set to trial" },
        { target: "Closed", label: "Close" },
      ];
    case "Closed":
      return [];
  }
}

export interface StatusChangeText {
  /** The dialog's title. */
  title: string;
  /** The confirming button: it names the action. */
  confirm: string;
  /** What will happen, in plain words, one item each. */
  effects: string[];
}

const suspendEffects = [
  "The dealer's users are locked out, within about a minute.",
  "Texts and emails stop. Only answers to STOP and HELP are still sent, and STOP replies are still recorded.",
  "Marketing campaigns pause until the dealer is reactivated.",
  "Follow-up steps and appointment reminders that fall due are not sent, now or later.",
  "New leads are kept, not processed. They are released when the dealer is reactivated.",
  "Customer replies are kept quietly. Nobody at the dealer is told until they come back.",
  "The dealer's website shows nothing (once websites are available).",
  "Staff can still view the dealer and change settings as the dealer.",
];

const releaseEffects = [
  "The dealer's users can sign in again, and texts and emails are sent again.",
  "Leads held during the suspension are released in the order they arrived. Each one's response clock starts now, not when it arrived.",
  "Paused marketing campaigns carry on within about 15 minutes with their original content, however old. " +
    "Cancel any that should not go out before you continue.",
];

const trialEffects = [
  "The dealer stays live, as on Active.",
  "Nothing happens automatically when the end date passes: the dealer stays on Trial until you change the status.",
];

const closeEffects = [
  "Closing cannot be undone. The dealer can never be given another status.",
  "The dealer's users are locked out, and nothing is sent except answers to STOP and HELP.",
  "New leads are refused and not stored. Leads held during a suspension are never processed.",
  "Ordinary customer replies are dropped.",
  "Marketing campaigns still sending end within about 15 minutes.",
  "The dealer is hidden from the dealer list unless you show closed dealers, and no one can view it as the dealer.",
];

/** The dialog's words for changing a dealer from `from` to `target`. */
export function statusChangeText(from: TenantStatus, target: TenantStatus): StatusChangeText {
  switch (target) {
    case "Suspended":
      return { title: "Suspend dealer", confirm: "Suspend dealer", effects: suspendEffects };
    case "Active":
      if (from === "Suspended") return { title: "Reactivate dealer", confirm: "Reactivate dealer", effects: releaseEffects };
      if (from === "Active") {
        return {
          title: "Set to Active again",
          confirm: "Set to Active again",
          effects: [
            "Use this when leads held during a suspension did not appear after the dealer was reactivated.",
            "It starts releasing the held leads again. Leads already released are not released twice.",
          ],
        };
      }
      return {
        title: "Make dealer active",
        confirm: "Make dealer active",
        effects: ["The dealer becomes a paying dealer. Nothing changes for its users.", "Any trial end date is removed."],
      };
    case "Trial":
      if (from === "Trial") return { title: "Change trial end date", confirm: "Save trial end date", effects: trialEffects };
      return {
        title: "Set to trial",
        confirm: "Set to trial",
        effects: from === "Suspended" ? [...releaseEffects, trialEffects[1] ?? ""] : trialEffects,
      };
    case "Closed":
      return { title: "Close dealer", confirm: "Close dealer", effects: closeEffects };
  }
}

/** The toast after a successful change: what changed, naming the dealer. `trialEndsAt` is the trial end shown ("15 Jan 2027"). */
export function statusChangedMessage(name: string, target: TenantStatus, trialEnd: string | undefined): string {
  switch (target) {
    case "Suspended":
      return `${name} is now suspended.`;
    case "Active":
      return `${name} is now active.`;
    case "Trial":
      return trialEnd === undefined ? `${name} is now on trial with no end date.` : `${name} is now on trial until ${trialEnd}.`;
    case "Closed":
      return `${name} is now closed.`;
  }
}

export const trialEndMessage = "Choose a day after today, or leave it empty.";
export const reasonMessages = { missing: "Enter a reason.", tooLong: `Use ${String(maxReasonLength)} characters or fewer.` };

export interface StatusFormOptions {
  target: TenantStatus;
  /** The dealer's name as shown: closing needs it typed exactly. */
  dealerName: string;
  /** The current time, read when the form is checked. */
  now: () => Date;
}

/**
 * The status dialog's rules, mirroring the server: a reason of 1 to 500 characters after trimming (given back trimmed); for Trial
 * an end date that is empty (no end date) or a day after today (see `isFutureUtcDay`); for Closed the dealer's name typed exactly
 * (case counts, spaces around it do not). Fields that do not apply to the target are ignored.
 */
export function statusFormSchema({ target, dealerName, now }: StatusFormOptions) {
  return z.object({
    reason: z.string().trim().min(1, { error: reasonMessages.missing }).max(maxReasonLength, { error: reasonMessages.tooLong }),
    trialEnd: z.string().refine((day) => target !== "Trial" || day === "" || isFutureUtcDay(day, now()), { error: trialEndMessage }),
    confirmName: z
      .string()
      .refine((typed) => target !== "Closed" || typed.trim() === dealerName.trim(), { error: "Type the dealer's name exactly as shown." }),
  });
}

export type StatusFormValues = z.input<ReturnType<typeof statusFormSchema>>;
