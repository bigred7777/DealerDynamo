import { z } from "zod";
import { isFutureUtcDay } from "../../app/dates";
import type { components } from "../../api/schema";
import { maxReasonLength } from "../../ui/CharacterCount/maxReasonLength";

/**
 * Changing a dealer's account status: which changes are offered, what each one says, and the dialog's rules. Pure; "now" is passed
 * in. The words follow the staff guide (docs/operations/admin-console.md, sections 1 and 2).
 *
 * The server (OpsEndpoints.SetStatusAsync, platform.usp_SetTenantStatus) allows any change, the same status included, except from
 * Closed (409 `tenant-closed`). Setting Trial again is how a trial end date is changed or removed; setting Active again restarts
 * the release of held leads (the guide's remedy when they do not appear).
 */

export type TenantStatus = components["schemas"]["OpsTenantDetail"]["status"];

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
        { target: "Trial", label: "Set to Trial" },
        { target: "Active", label: "Set to Active again" },
        { target: "Closed", label: "Close" },
      ];
    case "Trial":
      return [
        { target: "Active", label: "Make Active" },
        { target: "Trial", label: "Change trial end date" },
        { target: "Suspended", label: "Suspend" },
        { target: "Closed", label: "Close" },
      ];
    case "Suspended":
      return [
        { target: "Active", label: "Reactivate" },
        { target: "Trial", label: "Set to Trial" },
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

// Each sentence checked against the staff guide, docs/operations/admin-console.md sections 1 and 2.
const suspendEffects = [
  "The dealer's users are locked out, within about a minute.",
  "Texts and emails stop. STOP replies are always recorded, and STOP and HELP are still answered while the dealer keeps its " +
    "texting contract limit, texting connection and number, so keep them in place.",
  "Marketing campaigns pause until the dealer is reactivated.",
  "Follow-up steps and appointment reminders that fall due are not sent, now or later.",
  "New leads are kept, not processed. They are released when the dealer is reactivated.",
  "Replies from known customers go into their conversations quietly, without notifying anyone at the dealer, although managers " +
    "may still be alerted when an unclear reply needs an opt-out review.",
  "Texts and emails from people the dealer does not know are held, and become leads when the dealer is reactivated.",
  "The dealer's website shows nothing (once websites are available).",
  "Staff can still view the dealer and change settings as the dealer.",
];

const releaseEffectsBase = [
  "The dealer's users can sign in again, and texts and emails are sent again.",
  "Leads held during the suspension are released in the order they arrived. Each one's response clock starts now, not when it arrived.",
  "Held texts and emails from people the dealer does not know become leads, and staff at the dealer are notified then.",
  "Paused marketing campaigns carry on within about 15 minutes with their original content, however old. " +
    "Cancel any that should not go out before you continue.",
];

/** Going live again from Suspended; `remedy` names the menu item that restarts the release from the new status. */
const releaseEffects = (remedy: string) => [...releaseEffectsBase, `If the held leads do not appear, use ${remedy}.`];

const trialEffects = [
  "The dealer stays live, as on Active.",
  "Nothing happens automatically when the end date passes: the dealer stays on Trial until you change the status.",
];

const closeEffects = [
  "Closing cannot be undone. The dealer can never be given another status.",
  "The dealer's users are locked out, and nothing is sent except answers to STOP and HELP.",
  "If STOP confirmations still matter, keep its texting contract limit, texting connection and number in place.",
  "New leads are refused and not stored. Leads held during a suspension are never processed.",
  "Ordinary customer replies are dropped.",
  "Marketing campaigns still sending end within about 15 minutes.",
  "The dealer is hidden from the dealer list unless you show closed dealers, and no one can view it as the dealer.",
  "Its data is kept. Staff can still open it here and look at it, but nothing can be changed.",
];

/** The dialog's words for changing a dealer from `from` to `target`. */
export function statusChangeText(from: TenantStatus, target: TenantStatus): StatusChangeText {
  switch (target) {
    case "Suspended":
      return { title: "Suspend dealer", confirm: "Suspend dealer", effects: suspendEffects };
    case "Active":
      if (from === "Suspended") return { title: "Reactivate dealer", confirm: "Reactivate dealer", effects: releaseEffects("Set to Active again") };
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
        title: "Make Active",
        confirm: "Make dealer Active",
        effects: [
          "The dealer is marked Active instead of Trial. Nothing changes for its users: they keep using the platform as before.",
          "Any trial end date is removed.",
        ],
      };
    case "Trial":
      if (from === "Trial") return { title: "Change trial end date", confirm: "Save trial end date", effects: trialEffects };
      return {
        title: "Set to Trial",
        confirm: "Set to Trial",
        // On Trial the menu offers Make Active and Change trial end date, either of which starts the release again.
        effects:
          from === "Suspended" ? [...releaseEffects("Make Active or Change trial end date"), trialEffects[1] ?? ""] : trialEffects,
      };
    case "Closed":
      return { title: "Close dealer", confirm: "Close dealer", effects: closeEffects };
  }
}

/** The toast after a successful change: what changed, naming the dealer. `trialEnd` is the trial end shown ("15 Jan 2027"). */
export function statusChangedMessage(name: string, from: TenantStatus, target: TenantStatus, trialEnd: string | undefined): string {
  switch (target) {
    case "Suspended":
      return `${name} is now suspended.`;
    case "Active":
      return from === "Active" ? `Held leads for ${name} are being released again.` : `${name} is now active.`;
    case "Trial":
      return trialEnd === undefined ? `${name} is now on trial with no end date.` : `${name} is now on trial until ${trialEnd}.`;
    case "Closed":
      return `${name} is now closed.`;
  }
}

/**
 * The help under a staff write's Reason field (status changes, People and access). True of both: the reason is kept only in the
 * staff (`Ops:`) audit row with the operator's account, and the dealer's History shows the change as staff's without any reason
 * (AdminEndpoints' history projection never returns a reason or a staff identity).
 */
export const staffReasonHelp =
  "Why you are making this change. It is kept in DealerDynamo's own records with your staff account. The dealer's History shows the " +
  "change as made by “DealerDynamo staff” and never the reason.";

export const trialEndMessage = "Choose a day after today, or leave it empty.";
export const reasonMessages = { missing: "Enter a reason.", tooLong: `Use ${String(maxReasonLength)} characters or fewer.` };

export interface StatusFormOptions {
  target: TenantStatus;
  /** The dealer's name as shown: closing needs it typed exactly. */
  dealerName: string;
  /** The viewer's local today, read when the form is checked. */
  today: () => Date;
}

/**
 * The status dialog's rules, mirroring the server: a reason of 1 to 500 characters after trimming (given back trimmed); for Trial
 * an end date that is empty (no end date) or a day after today (see `isFutureUtcDay`); for Closed the dealer's name typed exactly
 * (case counts, spaces around it do not). Fields that do not apply to the target are ignored.
 */
export function statusFormSchema({ target, dealerName, today }: StatusFormOptions) {
  return z.object({
    reason: z.string().trim().min(1, { error: reasonMessages.missing }).max(maxReasonLength, { error: reasonMessages.tooLong }),
    trialEnd: z.string().refine((day) => target !== "Trial" || day === "" || isFutureUtcDay(day, today()), { error: trialEndMessage }),
    confirmName: z
      .string()
      .refine((typed) => target !== "Closed" || typed.trim() === dealerName.trim(), { error: "Type the dealer's name exactly as shown." }),
  });
}

export type StatusFormValues = z.input<ReturnType<typeof statusFormSchema>>;
