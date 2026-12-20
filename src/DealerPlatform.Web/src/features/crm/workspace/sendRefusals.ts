import { ApiError, NetworkError, problemType } from "../../../api/problem";
import { crmErrorMessage } from "../crmProblems";
import { formatStoreDateTime, zoneName } from "../crmTime";
import { workspaceWords } from "./workspaceWords";

const words = workspaceWords.refusals;

/** A refused send in plain words (design 5.3): what happened, the next step, and the one action the page offers for it, if any. */
export interface Refusal {
  title: string;
  next: string;
  /** "recordConsent": the customer's verbal agreement may be recorded. "details": the page's Details tab. Never a way round a rule. */
  action?: "recordConsent" | "details" | undefined;
}

export interface RefusalContext {
  channel: "Sms" | "Email";
  /** The acting store's name: the store that sends. */
  storeName: string;
  /** The acting store's zone: the earliest send time is said in it. */
  zone: string;
  /** The chosen point's consent as the page last read it. The server's `sms-no-optin` is the same for "no answer" and "opted out". */
  pointConsent?: "OptIn" | "OptOut" | "None" | undefined;
  /** The person may record consent (`customer.write` at some store). */
  canRecordConsent?: boolean | undefined;
}

const is = (error: ApiError, slug: string) => error.type === problemType(slug);

/** The words for a 400 `validation-failed` of a send (`MessageService.QueueAsync`), by field and the server's own sentence. */
function invalidSend(error: ApiError, ctx: RefusalContext): Refusal {
  const fields = error.fieldErrors ?? {};
  const said = (field: string) => (fields[field] ?? []).join(" ");
  const all = Object.keys(fields).map(said).join(" ");
  if (/cannot be read/.test(all)) return words.senderUnreadable;
  if (/Unknown merge fields/.test(all)) return words.unknownField;
  if (/after merge fields/.test(said("subject"))) return words.subjectTooLong;
  if (/after merge fields|At most/.test(said("body"))) return { title: words.tooLongFilled.title(ctx.channel), next: words.tooLongFilled.next };
  if (/empty/.test(said("body"))) return words.empty;
  if ("contactPoint" in fields || "templateId" in fields || "leadId" in fields) return words.changed;
  return { title: words.notSent, next: crmErrorMessage(error) };
}

/**
 * A refused send, in the dealer's words, with what to do next (design 5.3 and the plan's refusal table). Never the server's own
 * sentence, never anything the person typed, and never a way round a consent or opt-out rule: an opted-out point is told that only the
 * customer can start messages again, and nothing is offered.
 */
export function refusalFor(error: unknown, ctx: RefusalContext): Refusal {
  if (error instanceof NetworkError) return words.unclear;
  if (!(error instanceof ApiError)) return { title: words.notSent, next: crmErrorMessage(error) };
  if (error.status === 400) return invalidSend(error, ctx);
  if (error.status === 409) {
    if (is(error, "no-sender-address")) return { title: words.noSender.title(ctx.storeName, ctx.channel), next: words.noSender.next };
    if (is(error, "quiet-hours")) {
      if (error.notBefore === undefined) return { title: words.quietHours.title, next: words.noCommonWindow.next };
      return { title: words.quietHours.title, next: words.quietHours.next(formatStoreDateTime(error.notBefore, ctx.zone), zoneName(ctx.zone)) };
    }
    if (is(error, "quiet-hours-no-common-window")) return words.noCommonWindow;
    if (is(error, "sms-no-optin")) {
      if (ctx.pointConsent === "OptOut") return words.textsOptedOut;
      return ctx.canRecordConsent === true ? { ...words.noAgreement, action: "recordConsent" } : words.noAgreement;
    }
    if (is(error, "email-opted-out")) return words.emailOptedOut;
    if (is(error, "email-undeliverable")) return { ...words.bounced, action: "details" };
    // Every other refusal of a send is a consent rule (its slug is the rule's reason): never named, never worked round.
    return { ...words.otherConsent, action: "details" };
  }
  return { title: words.notSent, next: crmErrorMessage(error) };
}
