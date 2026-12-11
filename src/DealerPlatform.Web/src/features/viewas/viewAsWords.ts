import { formatInstant } from "../../app/dates";
import type { SessionEndReason } from "../admin/area/sessionEnd";

/** "Harbor Motors'" or "Example Dealer's". */
export function possessive(name: string): string {
  return /s$/i.test(name) ? `${name}'` : `${name}'s`;
}

/** What viewing means, in the start dialog. */
export const viewingMeans = "You will see exactly what this dealer's administrator sees. What you change is recorded as staff acting for the dealer.";

/** The dialog's line when another staff member has an open view of the same dealer: no names, no count. */
export const othersViewingLine = "Another staff member is also viewing as this dealer.";

/** The dealer's name while the area's overview has not arrived. */
export const unnamedDealer = "the dealer";

export function bannerLead(name: string): string {
  return name === unnamedDealer ? "You are viewing as the dealer's administrator." : `You are viewing as ${possessive(name)} administrator.`;
}

export const bannerRecorded = "Changes are recorded as staff acting for the dealer.";

export const suspendedLine = "This dealer is Suspended. Settings can still be changed.";

const minutesWord = (minutes: number) => (minutes === 1 ? "1 minute" : `${String(minutes)} minutes`);

/** The time left in words, with the end in the viewer's time ("20 minutes left, until 10 Dec 2026, 3:20 PM EST"). */
export function timeLeftText(msLeft: number, localEnd: number): string {
  const left = msLeft < 60_000 ? "Less than a minute left" : `${minutesWord(Math.ceil(msLeft / 60_000))} left`;
  return `${left}, until ${formatInstant(localEnd)}.`;
}

export function capText(localEnd: number): string {
  return `This view must end at ${formatInstant(localEnd)}. A view lasts at most 8 hours.`;
}

export const warningAnnouncement = "5 minutes left. Choose Stay 30 more minutes to carry on viewing.";

export function renewedAnnouncement(localEnd: number): string {
  return `You can carry on viewing until ${formatInstant(localEnd)}.`;
}

export const renewFailedLine = "We could not extend the view. Try again.";

/** After every forced stop. */
export const notSentLine = "Anything you had not saved has not been saved.";

/** The notice on the dealer's page after the view was stopped for `reason`. */
export function endedNotice(reason: SessionEndReason, name: string): string {
  switch (reason) {
    case "impersonation-expired":
      return `Viewing as ${name} has ended because its time ran out.`;
    case "impersonation-ended":
      return `Viewing as ${name} was ended, in another tab or by another staff member.`;
    case "tenant-closed":
      return `Viewing as ${name} has ended because the dealer was closed.`;
    case "impersonation-invalid":
      return `Viewing as ${name} has ended because the view is no longer valid.`;
  }
}

export function stoppedToast(name: string): string {
  return `You stopped viewing as ${name}.`;
}

export function stopUnconfirmedToast(name: string, localEnd: number): string {
  return `We could not confirm that viewing as ${name} ended. It ends by itself at ${formatInstant(localEnd)}, or end it from View as dealer admin on the dealer's page.`;
}

export function leftToast(name: string, msLeft: number): string {
  if (msLeft <= 0) return `You left the view of ${name}. Its time has run out.`;
  const minutes = Math.ceil(msLeft / 60_000);
  const left = msLeft < 60_000 ? "less than a minute" : minutes === 1 ? "1 more minute" : `${String(minutes)} more minutes`;
  return `You left the view of ${name}. It stays open for ${left}: choose View as dealer admin on the dealer's page to carry on.`;
}

/** The start dialog's title. */
export function startTitle(name: string): string {
  return `View ${name} as dealer admin`;
}
