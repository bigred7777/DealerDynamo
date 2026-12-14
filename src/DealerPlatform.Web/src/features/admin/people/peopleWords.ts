/**
 * The words of the People pages that are not the list's (user management Task 5), in the dealer's voice. `{Name}` is always the name
 * shown for the person (their name, or their address when the name is blank), never an address on its own where a name exists.
 */

export const inviteWords = {
  title: "Invite a person",
  intro: "We email them a link to join your dealership. The link works for 7 days.",
  nameLabel: "Name",
  nameHelp: "How your colleagues will see them.",
  emailLabel: "Email address",
  emailHelp: "The address they sign in with. It cannot be changed later.",
  submit: "Send invitation",
  cancel: "Cancel",
  loading: "Loading your stores and roles",
  loadFailed: "The invitation form could not be loaded",
  viewAsNote: "While staff are viewing as you, people can't be invited here.",
  notSent: "The invitation was not sent.",
  correctFields: "Correct the fields marked with a problem, then try again.",
  addressInUse: "Someone at your dealership already has this address.",
  nothingSent: "Nothing was sent.",
  tooMany: "Too many invitations in the last hour.",
  tooManyNothing: "Nothing was sent and no one was invited.",
  forbidden: "Only your dealership's administrators can invite people. Nothing was sent.",
  busy: "Someone else is changing your people right now. Nothing was sent. Try again in a moment.",
  otherwise: "Try again. If it keeps happening, contact DealerDynamo support.",
  unconfirmedLine: "Press Send invitation again. If they were invited, we will tell you and link to their page.",
} as const;

export const openPersonPage = (name: string | undefined) => (name === undefined ? "Open their page" : `Open ${name}'s page`);
export const unconfirmedInvite = (name: string) => `We could not confirm whether ${name} was invited.`;

export const administratorWords = {
  label: "Administrator",
  help: "Administrators can do everything at every store and manage your dealership here, including its people.",
  notYourOwn: "You cannot switch off your own Administrator. Another administrator must do it.",
  onlyYou: "You are your dealership's only administrator, so this stays on. Make someone else an administrator first.",
  onlyThem: (name: string) => `${name} is your only active administrator, so this stays on. Make someone else an administrator first.`,
} as const;

export const roleWords = {
  legend: "Roles",
  legendEachStore: "Roles at each store",
  help: "Choose what they can do. A person can have more than one role.",
  helpAdministrator: "An administrator can already do everything. Roles still apply if Administrator is switched off later.",
  nothingAssigned: "Make them an administrator or choose at least one role.",
  none: "No roles",
  others: (count: number) => (count === 1 ? "and 1 other role" : `and ${String(count)} other roles`),
} as const;

/** "about a minute" for 60 seconds or less, else "about {n} minutes" (rounded up). */
export function aboutMinutes(seconds: number): string {
  if (seconds <= 60) return "about a minute";
  return `about ${String(Math.ceil(seconds / 60))} minutes`;
}

/** The hourly limit, and when to try again (from `Retry-After`; without one, "later"). */
export function tooManyLine(retryAfterSeconds: number | undefined): string {
  const when = retryAfterSeconds === undefined ? "later" : `in ${aboutMinutes(retryAfterSeconds)}`;
  return `Your dealership can send up to 20 invitation emails an hour. Try again ${when}.`;
}

/** The two-factor reset limit, and when to try again (from `Retry-After`; without one, "later"). */
export function resetTooManyLine(retryAfterSeconds: number | undefined): string {
  const when = retryAfterSeconds === undefined ? "later" : `in ${aboutMinutes(retryAfterSeconds)}`;
  return `Your dealership can reset two-factor up to 10 times an hour. Try again ${when}.`;
}

/** Toasts for an invitation whose answer came after the page was left. */
export const inviteLeftWords = {
  invited: (name: string) => `${name} is invited.`,
  notSent: (name: string) => `${name} is invited, but the email could not be sent. Open People to send it again.`,
  refused: (name: string) => `${name} was not invited.`,
  unconfirmed: (name: string) => `We could not confirm whether ${name} was invited. Check People before you try again.`,
} as const;

/** The list's notices after an invitation. */
export const listNoticeWords = {
  invited: (name: string) => `${name} is invited. We emailed them a link to join, which works for 7 days.`,
  notSent: (name: string) => `${name} is invited, but the email could not be sent.`,
  notSentLine: "They cannot join until they get it.",
  sendAgain: "Send again",
  sent: (name: string) => `The invitation was sent to ${name}.`,
  failedAgain: "The email could not be sent again. Try again later.",
  alreadyJoined: (name: string) => `${name} has already joined, so there is nothing to send.`,
  gone: "This person is no longer listed.",
  someone: "The person",
} as const;

export const personWords = {
  pageTitle: "Person",
  loading: "Loading this person",
  loadFailed: "This person could not be loaded",
  notFoundTitle: "Person not found",
  notFoundText: "No one at your dealership is at this address.",
  backToPeople: "Back to People",
  people: "People",
  you: "You",
  administrator: "Administrator",
  email: "Email address",
  status: "Status",
  roles: "Roles",
  yes: "Yes",
  no: "No",
  viewAsNote: "While staff are viewing as you, people can't be changed here.",
  noDeactivateYourself: "You cannot deactivate yourself. Another administrator must do it.",
  sendAgain: "Send again",
  withdraw: "Withdraw invitation",
  edit: "Edit",
  deactivate: "Deactivate",
  reactivate: "Reactivate",
  resetTwoFactor: "Reset two-factor",
  inviteAgain: "Invite again",
  active: "Active",
  deactivated: "Deactivated",
  withdrawn: "Invitation withdrawn. They never joined.",
  expired: "Invited. The invitation expired. Send again to give them a new link.",
  expires: (day: string) => `Invited. The invitation expires ${day}.`,
} as const;

export const editWords = {
  heading: (name: string) => `Edit ${name}`,
  emailLine: (email: string) => `Email address: ${email}. It cannot be changed.`,
  save: "Save changes",
  cancel: "Cancel",
  savedAccess: (name: string) => `Saved. Changes to what ${name} can do apply within a minute.`,
  saved: "Saved.",
  nothingChanged: "Nothing changed.",
  notSaved: "Your changes were not saved.",
  changedTitle: (name: string) => `${name} was changed while you were editing.`,
  changedLine: "Reload to start again from what is saved now. Your changes here are not kept.",
  reload: "Reload",
} as const;

export const confirmWords = {
  withdrawTitle: (name: string) => `Withdraw ${name}'s invitation?`,
  withdrawBody: "The link we emailed them stops working. They stay listed under Deactivated, and you can invite them again later.",
  withdrawConfirm: "Withdraw invitation",
  withdrawKeep: "Keep the invitation",
  deactivateTitle: (name: string) => `Deactivate ${name}?`,
  deactivateBody:
    "They can no longer sign in and are signed out within a minute. Their roles and history are kept, and you can reactivate them later.",
  deactivateConfirm: "Deactivate",
  deactivateKeep: "Keep them active",
  resetTitle: (name: string) => `Reset ${name}'s two-factor?`,
  resetBody:
    "Their authenticator app and recovery codes stop working, and they are signed out everywhere within a minute. Their password does not change. The next time they sign in, they set up their authenticator app again and save new recovery codes. We email them to tell them. Do this only when you are sure it is really them asking.",
  resetConfirm: "Reset two-factor",
  resetKeep: "Keep their two-factor",
} as const;

export const doneWords = {
  sentAgain: (name: string) => `The invitation was sent to ${name} again. The earlier link no longer works.`,
  invitedAgain: (name: string) => `${name} is invited again. We emailed them a new link, which works for 7 days.`,
  withdrawn: (name: string) => `${name}'s invitation is withdrawn. The link no longer works.`,
  /** Withdraw on a person who accepted in the meantime: the server deactivated them instead. */
  joinedThenDeactivated: (name: string) => `${name} had already joined, so they are now deactivated. They will be signed out within a minute.`,
  deactivated: (name: string) => `${name} is deactivated. They will be signed out within a minute.`,
  reactivated: (name: string) => `${name} is active again, with the same roles as before.`,
  reset: (name: string) => `${name}'s two-factor is reset. They will be signed out within a minute.`,
  resetLine: "We emailed them to say so. The next time they sign in, they set up their authenticator app again.",
  /** The reset stands, but the email telling them could not be sent. */
  resetNotTold: (name: string) => `${name}'s two-factor is reset, but the email to tell them could not be sent.`,
  resetNotToldLine: "Let them know yourself. The next time they sign in, they set up their authenticator app again.",
  /** After the page was left. */
  resetLeft: (name: string) => `${name}'s two-factor is reset.`,
} as const;

export const refusalWords = {
  notDone: "This was not done.",
  emailFailed: "A new invitation was made, but the email could not be sent.",
  emailFailedLine: "Try Send again later.",
  notInvitable: (name: string) => `${name} has already joined, so there is no invitation to send.`,
  notJoined: (name: string) => `${name} never joined, so they cannot be reactivated. Use Invite again instead.`,
  /**
   * A reset refused with 409 `person-not-joined`. Reset is offered only for an Active person (who has joined, which cannot be undone),
   * so this is the server refusing the account itself (no linked account, or an operator's): only support can look into it.
   */
  resetNotJoined: (name: string) => `${name}'s two-factor could not be reset. Contact DealerDynamo support.`,
  resetYourself: "You cannot reset your own two-factor. Another administrator or DealerDynamo support can do it.",
  lastAdministrator:
    "Your dealership needs at least one active administrator, so nothing was changed. Make someone else an administrator first.",
  forbidden: "Only your dealership's administrators can change people. Nothing was changed.",
  gone: "This person is no longer listed. Nothing was changed.",
  busy: "Someone else is changing your people right now. Nothing was changed. Try again in a moment.",
  unconfirmed: "We could not confirm whether this was done. The page has been read again: check it before you try again.",
  notSentAgain: "The invitation was not sent.",
  /** After the page was left: the server refused the change (a 4xx). */
  left: (name: string) => `Your change to ${name} was not made.`,
  /** After the page was left: no answer, or a server error, so the change may or may not have been made. */
  leftUnknown: (name: string) => `We could not confirm whether your change to ${name} was made. Check People before you try again.`,
  /** After the page was left: Send again or Invite again made a new invitation, but its email failed. */
  leftEmailFailed: (name: string) =>
    `A new invitation was made for ${name}, but the email could not be sent. Open People to send it again.`,
} as const;
