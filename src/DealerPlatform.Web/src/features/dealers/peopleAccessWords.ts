import { ApiError, problemType, reasonCodeOf } from "../../api/problem";
import { describeReason } from "../../api/reasonCodes";
import type { components } from "../../api/schema";
import { maxReasonLength } from "../../ui/CharacterCount/maxReasonLength";
import { aboutMinutes } from "../admin/people/peopleWords";
import { staffReasonHelp } from "./statusChanges";

/**
 * The words of "People and access" on a dealer's page in the staff console (account recovery Task 4, spec R1 to R3 and R5), in the staff
 * voice, and the pure rules that pick them. `{Name}` is always the person's name as the dealer gave it: staff never see an address.
 */

export type DealerPerson = components["schemas"]["OpsTenantPerson"];

/** Which staff write a dialog makes. */
export type PeopleWrite = "make" | "reset" | "invite";

export const sectionWords = {
  title: "People and access",
  intro:
    "The dealer's people, by name. Use these tools when the dealer cannot help themselves, for example when no administrator can sign in. " +
    "Inviting an administrator, making someone an administrator and resetting two-factor each need a reason, which is kept in " +
    "DealerDynamo's own records with your staff account. The dealer's History shows each change as made by “DealerDynamo staff” and " +
    "never shows the reason.",
  pendingHeading: "Administrators waiting to join",
  everyoneHeading: "Everyone at this dealer",
  caption: (dealer: string) => `People at ${dealer}`,
  nameColumn: "Name",
  statusColumn: "Status",
  administratorColumn: "Administrator",
  actionsColumn: "Actions",
  yes: "Yes",
  no: "No",
  empty: "No one is listed at this dealer yet.",
  loading: "Loading the dealer's people",
  loadFailed: "The dealer's people could not be loaded.",
  invite: "Invite an administrator",
  make: "Make administrator",
  reset: "Reset two-factor",
} as const;

/** The status column: a withdrawn invitation is Deactivated without ever having joined. */
export function personStatusWords(person: Pick<DealerPerson, "state" | "joined">): string {
  switch (person.state) {
    case "Active":
      return "Active";
    case "Invited":
      return "Invited, not joined yet";
    case "Deactivated":
      return person.joined ? "Deactivated" : "Invitation withdrawn";
    default:
      return person.state;
  }
}

/** "Make administrator" is offered for an Active person who is not an administrator (spec R1). */
export const canMakeAdministrator = (person: DealerPerson) => person.state === "Active" && !person.isAdministrator;
/** "Reset two-factor" is offered for anyone who has joined, a Deactivated person included (spec R5). */
export const canResetTwoFactor = (person: DealerPerson) => person.joined;
/** The administrators still to accept their invitation, as `pendingAdministrators` of the dealer's detail would list them. */
export const isPendingAdministrator = (person: DealerPerson) => person.state === "Invited" && person.isAdministrator;

export const reasonFieldWords = {
  label: "Reason",
  help: staffReasonHelp,
  server: `Enter a reason of 1 to ${String(maxReasonLength)} characters.`,
} as const;

export const dialogWords = {
  cancel: "Cancel",
  inviteTitle: "Invite an administrator",
  inviteDescription: (dealer: string) =>
    `We email them a link to join ${dealer} as an administrator at every store. The link works for 7 days.`,
  nameLabel: "Name",
  nameHelp: "How the dealer's people will see them. Up to 100 characters.",
  emailLabel: "Email address",
  emailHelp: "The address they sign in with. It cannot be changed later, and it is not shown here again.",
  inviteConfirm: "Send invitation",
  makeTitle: (name: string) => `Make ${name} an administrator?`,
  makeDescription: (dealer: string) =>
    `They get the Administrator role at every store of ${dealer}, so they can do everything there and manage the dealer's people. ` +
    "Their other roles stay. We email them to tell them.",
  makeConfirm: "Make administrator",
  resetTitle: (name: string) => `Reset ${name}'s two-factor?`,
  resetDescription:
    "Their authenticator app and recovery codes stop working, and they are signed out everywhere within a minute. Their password does " +
    "not change. The next time they sign in, they set up their authenticator app again and save new recovery codes. We email them to " +
    "tell them. Do this only when you are sure the request really comes from them or their dealer.",
  resetConfirm: "Reset two-factor",
} as const;

/** What the section says after a write: a Banner's tone, title and lines. */
export interface PeopleNotice {
  tone: "good" | "warn" | "neutral";
  title: string;
  lines: string[];
}

export const doneWords = {
  invited: (name: string): PeopleNotice => ({
    tone: "good",
    title: `${name} is invited as an administrator. We emailed them a link to join, which works for 7 days.`,
    lines: [],
  }),
  invitedNotSent: (name: string): PeopleNotice => ({
    tone: "warn",
    title: `${name} is invited as an administrator, but the email could not be sent.`,
    lines: ["They cannot join until they get it. Use Send invitation again under Administrators waiting to join."],
  }),
  made: (name: string): PeopleNotice => ({
    tone: "good",
    title: `${name} is now an administrator at every store. We emailed them to say so. Changes to what they can do apply within a minute.`,
    lines: [],
  }),
  madeNotTold: (name: string): PeopleNotice => ({
    tone: "warn",
    title: `${name} is now an administrator at every store, but the email to tell them could not be sent.`,
    lines: ["Let them know another way, for example through whoever asked for this."],
  }),
  alreadyAdministrator: (name: string): PeopleNotice => ({
    tone: "neutral",
    title: `${name} is already an administrator. Nothing was changed.`,
    lines: [],
  }),
  /** "Signed out within a minute" only for an Active person: a Deactivated one cannot be signed in. */
  reset: (name: string, active: boolean): PeopleNotice => ({
    tone: "good",
    title: active ? `${name}'s two-factor is reset. They will be signed out within a minute.` : `${name}'s two-factor is reset.`,
    lines: ["We emailed them to say so. The next time they sign in, they enter their password and set up their authenticator app again."],
  }),
  resetNotTold: (name: string): PeopleNotice => ({
    tone: "warn",
    title: `${name}'s two-factor is reset, but the email to tell them could not be sent.`,
    lines: [
      "Let them know another way, for example through whoever asked for this. The next time they sign in, they set up their authenticator app again.",
    ],
  }),
} as const;

export const refusalWords = {
  notChanged: "Nothing was changed.",
  notInvited: "The invitation was not sent.",
  correctFields: "Correct the fields marked with a problem, then try again.",
  addressInUse: "Someone at this dealer already has this address.",
  addressInUseLine:
    "If they are Active in the list, use Make administrator. If they are waiting to join as an administrator, send their invitation " +
    "again. Otherwise staff cannot change them: invite the administrator at another address, or make another Active person an " +
    "administrator, who can then reactivate them or invite them again.",
  notActive: (name: string) => `${name} is not active, so they cannot be made an administrator. Nothing was changed.`,
  notActiveLine: "The list has been read again. To add an administrator, use Invite an administrator.",
  /**
   * A reset refused with 409 `person-not-joined`: reset is offered only for someone who has joined (and joining cannot be undone), so
   * this is the server refusing the account itself (no linked account, or an operator's): a list read again does not help.
   */
  resetNeedsEngineer: (name: string) => `${name}'s two-factor could not be reset. Their account needs an engineer to look at it.`,
  listReadAgain: "The list has been read again.",
  gone: (name: string) => `${name} is no longer listed at this dealer. Nothing was changed.`,
  dealerGone: "This dealer no longer exists.",
  noAdministratorRole: "This dealer has no administrator role, so no one can be made an administrator. Tell engineering.",
  busy: "The dealer's people are being changed right now. Nothing was changed. Try again in a moment.",
  forbidden: "You do not have access to change this dealer's people. If you think you should, ask whoever manages staff accounts.",
  closed: (dealer: string) => `${dealer} is closed, so nothing about its people can be changed. Nothing was changed.`,
  unconfirmedLine: "What you typed is still here. Check the list before you try again.",
} as const;

/** "Send invitation again" (and the new-dealer page's "Send again") refused with 503: the dealer's People lock was busy. */
export const resendBusyLine = "The dealer's people are being changed right now. Try again in a moment.";

/** The two-factor reset limit, and when to try again (from `Retry-After`; without one, "later"). */
export function resetTooManyLine(retryAfterSeconds: number | undefined): string {
  const when = retryAfterSeconds === undefined ? "later" : `in ${aboutMinutes(retryAfterSeconds)}`;
  return `Two-factor can be reset up to 10 times an hour for each dealer, counting resets by the dealer's own administrators. Try again ${when}.`;
}

/** "We could not confirm whether ..." for a write that got no answer, or a server error (it may have been made). */
export function unconfirmedTitle(write: PeopleWrite, name: string): string {
  switch (write) {
    case "make":
      return `We could not confirm whether ${name} was made an administrator.`;
    case "reset":
      return `We could not confirm whether ${name}'s two-factor was reset.`;
    case "invite":
      return `We could not confirm whether ${name} was invited.`;
  }
}

/** Toasts for a write whose answer came after the section was gone (the page was left). */
export const leftWords = {
  refused: (write: PeopleWrite, name: string) => {
    switch (write) {
      case "make":
        return `${name} was not made an administrator.`;
      case "reset":
        return `${name}'s two-factor was not reset.`;
      case "invite":
        return `${name} was not invited.`;
    }
  },
  unconfirmed: (write: PeopleWrite, name: string) =>
    `${unconfirmedTitle(write, name)} Check the dealer's People and access before you try again.`,
} as const;

/** The invite form's fields, as the server names them in `errors`. */
export type InviteField = "displayName" | "email" | "reason";

/**
 * How a refused staff write is handled:
 * - `fields`: stays in the dialog, each field its message (focus to the first), with `lines` in the dialog's banner.
 * - `dialog`: stays in the dialog with `lines` in its banner (the first line is the banner's title).
 * - `stale`: the list was out of date (or, for a reset refused with `person-not-joined`, trying again cannot help): the dialog closes,
 *   the list is read again, and the section says `notice`.
 * - `closed`: the dealer is Closed: the dialog closes, the dealer is read again, and a toast says so.
 * - `unconfirmed`: no answer or a server error: it may have been made; stays in the dialog, the list is read again.
 */
export type Refusal =
  | { kind: "fields"; fields: Partial<Record<InviteField, string>>; lines: string[] }
  | { kind: "dialog"; lines: string[] }
  | { kind: "stale"; notice: PeopleNotice }
  | { kind: "closed" }
  | { kind: "unconfirmed"; lines: string[] };

/** The server's own field sentences that may be shown as they are: they are the dealer's invite rules (personRules) word for word. */
const knownFieldSentences = new Set([
  "Enter an email address.",
  "This address is too long to sign in with.",
  "Enter a valid email address, like name@example.com.",
  "Enter a name.",
  "A name is at most 100 characters.",
  "A name cannot contain hidden or control characters.",
]);

const is = (error: ApiError, slug: string) => error.type === problemType(slug);

/**
 * The handling of a refused or failed staff write `write` for the person `name` (for `invite`, the name typed). `error` is what the
 * request threw or answered; undefined for a 401 (the sign-in layer takes over).
 */
export function refusalOf(write: PeopleWrite, error: unknown, name: string, retryAfterSeconds?: number): Refusal | undefined {
  const title: string = write === "invite" ? refusalWords.notInvited : refusalWords.notChanged;
  if (!(error instanceof ApiError) || error.status >= 500) {
    if (error instanceof ApiError && error.status === 503 && is(error, "service-unavailable")) {
      return { kind: "dialog", lines: [title, refusalWords.busy] };
    }
    return { kind: "unconfirmed", lines: [unconfirmedTitle(write, name), refusalWords.unconfirmedLine] };
  }
  if (error.status === 401) return undefined;
  if (is(error, "tenant-closed")) return { kind: "closed" };
  // A malformed request answers 400 `validation-failed` without an `errors` map: it is not a field refusal, and goes to the general
  // words at the end ("Nothing was changed." or "The invitation was not sent.", with the server's title).
  if (error.status === 400 && is(error, "validation-failed") && error.fieldErrors !== undefined) {
    const fields: Partial<Record<InviteField, string>> = {};
    const lines = [title];
    for (const [key, messages] of Object.entries(error.fieldErrors)) {
      if (key === "reason") fields.reason = reasonFieldWords.server;
      else if (write === "invite" && (key === "displayName" || key === "email")) {
        const sentence = messages.find((message) => knownFieldSentences.has(message));
        fields[key] = sentence ?? (key === "email" ? "Enter a valid email address, like name@example.com." : "Enter a valid name.");
      } else lines.push(error.message);
    }
    if (Object.keys(fields).length > 0) lines.push(refusalWords.correctFields);
    return { kind: "fields", fields, lines };
  }
  if (is(error, "person-address-in-use")) {
    return { kind: "fields", fields: { email: refusalWords.addressInUse }, lines: [title, refusalWords.addressInUseLine] };
  }
  if (is(error, "person-not-active")) {
    return { kind: "stale", notice: { tone: "warn", title: refusalWords.notActive(name), lines: [refusalWords.notActiveLine] } };
  }
  if (write === "reset" && is(error, "person-not-joined")) {
    return { kind: "stale", notice: { tone: "warn", title: refusalWords.resetNeedsEngineer(name), lines: [refusalWords.notChanged] } };
  }
  if (error.status === 404) {
    if (write === "invite") return { kind: "dialog", lines: [title, refusalWords.dealerGone] };
    return { kind: "stale", notice: { tone: "warn", title: refusalWords.gone(name), lines: [refusalWords.listReadAgain] } };
  }
  if (error.status === 429) return { kind: "dialog", lines: [title, resetTooManyLine(retryAfterSeconds)] };
  if (error.status === 403) return { kind: "dialog", lines: [title, refusalWords.forbidden] };
  if (error.status === 409 && is(error, "conflict")) return { kind: "dialog", lines: [title, refusalWords.noAdministratorRole] };
  const lines = [title];
  const code = reasonCodeOf(error);
  if (code === undefined) lines.push(error.message);
  else {
    const reason = describeReason(code);
    lines.push(reason.title, reason.remedy, `Code for support: ${code}`);
  }
  return { kind: "dialog", lines };
}
