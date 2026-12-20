import type { TimelineItem } from "../crmTypes";
import { workspaceWords } from "./workspaceWords";

const words = workspaceWords.history;

export type Channel = "Sms" | "Email";

/** A message to or from the customer, with what happened to it. */
export interface MessageEntry {
  kind: "message";
  id: string;
  at: string;
  channel: Channel;
  direction: "Inbound" | "Outbound";
  /** Outbound only. */
  state: "Queued" | "Sent" | "Delivered" | "NotSent" | undefined;
  /** For a message not sent: why, in words. */
  failure: string | undefined;
  /** A later fact about the message (it bounced after it was delivered). */
  later: string | undefined;
  subject: string | null;
  body: string;
  /** The body is HTML (an outbound email): shown as text from an inert parse, never as HTML. */
  html: boolean;
  /** Who wrote it (a person's own message only). */
  by: string | undefined;
}

/** Anything else that happened: a call, note, visit, task completed, or what the system noted, in words. */
export interface EventEntry {
  kind: "event";
  id: string;
  at: string;
  title: string;
  /** Short facts under the title (outcome, length, reason). */
  lines: string[];
  /** Text a person wrote (a note's body, lead comments), shown as written. */
  body: string | undefined;
  by: string | undefined;
}

export type HistoryEntry = MessageEntry | EventEntry;

/** System notes about one message (their body names it): folded into it, never listed with their ids and slugs. */
const messageNotes = new Set(["message_failed", "confirmed_sent", "bounced_after_delivery"]);
const gateReasons = new Set(["channel-not-entitled", "channel-disabled", "no-connection", "channel-not-live", "email-sender-not-provisioned", "connection-auth-failed"]);

const guid = /message ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/i;
const channelOfNote = (body: string): Channel | undefined => (body.startsWith("Sms ") ? "Sms" : body.startsWith("Email ") ? "Email" : undefined);

/** Why a message was not sent, in words, from the failure note's reason slug (`MessageSender.Fail`). */
export function failureWords(reason: string | undefined, channel: Channel | undefined): string {
  const r = words.reasons;
  if (reason === undefined) return r.couldNot;
  if (reason === "send-outcome-unknown") return r.unknownOutcome;
  if (reason === "sms-no-optin") return r.smsNoOptIn;
  if (reason === "email-opted-out") return r.emailOptedOut;
  if (reason === "email-undeliverable") return r.bounced;
  if (reason === "quiet-hours" || reason === "expired-quiet-hours") return r.quietHours;
  if (reason === "quiet-hours-no-common-window") return r.noCommonWindow;
  if (reason === "tenant-inactive") return r.paused;
  if (reason === "allowance-exceeded") return r.allowance(channel);
  if (gateReasons.has(reason)) return r.gate(channel);
  if (reason.startsWith("provider-optout")) return r.providerOptOut(channel);
  return r.couldNot;
}

/** The reason slug a failure note ends with ("... was not sent: {reason}." or "...: send-outcome-unknown."). */
function reasonOf(body: string): string | undefined {
  if (body.includes("send-outcome-unknown")) return "send-outcome-unknown";
  return /was not sent: (.+?)\.(?: |$)/.exec(body)?.[1];
}

const nameOf = (item: TimelineItem) => item.userDisplayName ?? undefined;

function eventOf(item: TimelineItem): EventEntry | undefined {
  const base = { kind: "event" as const, id: item.id, at: item.at, lines: [] as string[], body: undefined as string | undefined, by: nameOf(item) };
  const body = item.body ?? undefined;
  const person = item.userId !== null || item.userDisplayName !== null;
  switch (item.kind) {
    case "Call": {
      const lines = [...(item.outcome === null ? [] : [words.outcome(item.outcome)]), ...(item.durationSeconds === null ? [] : [words.minutes(item.durationSeconds)])];
      return { ...base, title: words.call(item.direction), lines, body };
    }
    case "Sms":
    case "Email":
      return { ...base, title: words.logged(item.kind, item.direction), lines: item.outcome === null ? [] : [words.outcome(item.outcome)], body };
    case "Visit":
      return { ...base, title: words.visit, lines: item.outcome === null ? [] : [words.outcome(item.outcome)], body };
    case "TaskCompleted": {
      const title = body?.replace(/^Task completed: /, "");
      return { ...base, title: words.taskCompleted, lines: [...(title === undefined || title === "" ? [] : [title]), ...(item.outcome === null ? [] : [words.outcome(item.outcome)])] };
    }
    default:
      break;
  }
  // A note. One the system wrote names an outcome slug: said in words, its server sentence (ids, slugs) never shown.
  if (!person) {
    switch (item.outcome) {
      case "opted_out":
        return { ...base, title: words.system.optedOut(/opted out of (Sms|Email)/.exec(body ?? "")?.[1] as Channel | undefined) };
      case "sla_breached":
        return { ...base, title: words.system.slaBreached };
      case "process_stopped":
        return { ...base, title: words.system.processStopped };
      case "process_step_skipped":
        return { ...base, title: words.system.processStepSkipped };
      default:
        break;
    }
    // The comments sent with a lead are the customer's own words (a note in their direction).
    if (item.direction === "Inbound") return { ...base, title: words.leadComments, body };
  }
  return { ...base, title: words.note, lines: item.outcome === null || !person ? [] : [words.outcome(item.outcome)], body };
}

/**
 * The history as the page shows it (design 5.3): the server's rows, newest first as sent (pages joined in order), with each note about a
 * message folded into that message: a failure's reason (`message_failed`) and a late bounce become words on the message, a late
 * confirmation is dropped (the message's state says it). A failure note whose message is not loaded (an earlier page, or a store the
 * person cannot see) stands alone, in words. No id or reason slug ever reaches a word.
 */
export function historyItems(items: readonly TimelineItem[]): HistoryEntry[] {
  const notes = new Map<string, TimelineItem[]>();
  const loaded = new Set(items.filter((i) => i.type === "Message").map((i) => i.id.toLowerCase()));
  for (const item of items) {
    if (item.type !== "Activity" || item.outcome === null || !messageNotes.has(item.outcome)) continue;
    const of = guid.exec(item.body ?? "")?.[1]?.toLowerCase();
    if (of !== undefined) notes.set(of, [...(notes.get(of) ?? []), item]);
  }

  const entries: HistoryEntry[] = [];
  for (const item of items) {
    if (item.type === "Message") {
      const channel: Channel = item.channel === "Email" ? "Email" : "Sms";
      const direction = item.direction === "Inbound" ? "Inbound" : "Outbound";
      const about = notes.get(item.id.toLowerCase()) ?? [];
      const failed = about.find((n) => n.outcome === "message_failed");
      const bounced = about.some((n) => n.outcome === "bounced_after_delivery");
      const status = item.deliveryStatus;
      const state =
        direction === "Inbound"
          ? undefined
          : status === "Failed"
            ? "NotSent"
            : status === "Delivered"
              ? "Delivered"
              : status === "Sent"
                ? "Sent"
                : "Queued";
      entries.push({
        kind: "message",
        id: item.id,
        at: item.at,
        channel,
        direction,
        state,
        failure: state === "NotSent" ? failureWords(failed === undefined ? undefined : reasonOf(failed.body ?? ""), channel) : undefined,
        later: bounced ? words.bouncedLater : undefined,
        subject: item.subject,
        body: item.body ?? "",
        html: channel === "Email" && direction === "Outbound",
        by: direction === "Outbound" ? nameOf(item) : undefined,
      });
      continue;
    }
    if (item.outcome !== null && messageNotes.has(item.outcome)) {
      const of = guid.exec(item.body ?? "")?.[1]?.toLowerCase();
      if (of !== undefined && loaded.has(of)) continue;
      const channel = channelOfNote(item.body ?? "");
      if (item.outcome === "message_failed") {
        entries.push({ kind: "event", id: item.id, at: item.at, title: words.notSentAlone(channel), lines: [failureWords(reasonOf(item.body ?? ""), channel)], body: undefined, by: undefined });
      } else if (item.outcome === "bounced_after_delivery") {
        entries.push({ kind: "event", id: item.id, at: item.at, title: words.bouncedAlone, lines: [], body: undefined, by: undefined });
      }
      continue;
    }
    const event = eventOf(item);
    if (event !== undefined) entries.push(event);
  }
  return entries;
}
