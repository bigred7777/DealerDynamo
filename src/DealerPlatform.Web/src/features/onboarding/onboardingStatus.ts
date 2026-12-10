import { formatDate } from "../../app/dates";
import type { StepDefinition } from "./stepCatalog";
import type { Channel, Connection, StepView } from "./types";

/**
 * A step's status as the wizard shows it, in six words. From the server's step:
 * - `NotStarted` → Not started. Also an `InProgress` step that the step named by its catalog `preparedBy` set up and that has not
 *   been run since (the campaign step creates the messaging service and leaves its step `InProgress`).
 * - `InProgress` with no error, updated less than `staleAfterMs` before `now` → In progress (an action is running now; polled).
 *   `now` is the server's time as the page knows it (the injected clock corrected by the server's `Date` header, see `useOnboarding`).
 * - `InProgress` with an error (`provider-outcome-unknown`, `provider-unavailable`) or updated longer ago → Needs attention, marked
 *   `unfinished`: nothing will move it, so staff run the step again (it checks what already exists before creating anything).
 * - `WaitingOnProvider` → Waiting (polled slowly: the server asks the provider every 15 minutes).
 * - `ActionRequired` → Needs attention, with the code in `lastError`.
 * - `Failed` → Failed. Only staff set it, and only on a step completed by hand.
 * - `Done` → Done; with a `lastError` it carries a note (a warning, or "a new test text is on its way").
 * Manual steps never run, so `InProgress` on one is simply In progress, never polled and never unfinished.
 */
export type StepState = "notStarted" | "inProgress" | "waiting" | "needsAttention" | "failed" | "done";

export const stateWords: Readonly<Record<StepState, string>> = {
  notStarted: "Not started",
  inProgress: "In progress",
  waiting: "Waiting",
  needsAttention: "Needs attention",
  failed: "Failed",
  done: "Done",
};

/**
 * The words a server status reads as when nothing else is known about the step (its error, its age, the step before it): for what a
 * change is expected to look like once it lands (the rail does not announce the person's own change a second time).
 */
export function wordsForServerStatus(status: string | null | undefined): string | undefined {
  switch (status) {
    case "NotStarted":
      return stateWords.notStarted;
    case "InProgress":
      return stateWords.inProgress;
    case "WaitingOnProvider":
      return stateWords.waiting;
    case "ActionRequired":
      return stateWords.needsAttention;
    case "Failed":
      return stateWords.failed;
    case "Done":
      return stateWords.done;
    default:
      return undefined;
  }
}

/** How often a step on screen asks for a re-read: `fast` while an action runs, `slow` while it waits on the provider. */
export type PollSpeed = "fast" | "slow" | false;

export interface StepStatus {
  state: StepState;
  words: string;
  /** The code to explain (Needs attention, Failed), or of a Done step's note. */
  code?: string | undefined;
  /** In progress but nothing will finish it: run the step again. */
  unfinished?: boolean | undefined;
  /** A Done step's note: `warn` for a known problem (run again), `info` for something on its way. */
  note?: "warn" | "info" | undefined;
  polls: PollSpeed;
}

/** An `InProgress` step older than this is no longer running: the request that set it ended without finishing it. */
export const staleAfterMs = 5 * 60_000;
export const fastPollMs = 15_000;
export const slowPollMs = 60_000;

/** Done-step codes that are not a problem: something is on its way. */
const infoCodes = new Set(["test-send-pending", "webhook-promote-pending"]);

function status(state: StepState, extra: Partial<StepStatus> = {}): StepStatus {
  return { state, words: stateWords[state], polls: false, ...extra };
}

export interface ServerStepContext {
  definition: Pick<StepDefinition, "manual" | "preparedBy">;
  /** The step named by the definition's `preparedBy`, as the server sent it (undefined when it has none). */
  preparer?: StepView | undefined;
  /** The server's time as the page knows it. */
  now: Date;
}

/** The status of a step whose source is the server's step (see `StepState`). */
export function serverStepStatus(step: StepView, { definition, preparer, now }: ServerStepContext): StepStatus {
  const code = step.lastError ?? undefined;
  switch (step.status) {
    case "NotStarted":
      return status("notStarted");
    case "WaitingOnProvider":
      return status("waiting", { polls: "slow" });
    case "ActionRequired":
      return status("needsAttention", { code });
    case "Failed":
      return status("failed", { code });
    case "Done":
      return status("done", code === undefined ? {} : { code, note: infoCodes.has(code) ? "info" : "warn" });
    case "InProgress": {
      if (definition.manual) return status("inProgress");
      const updated = step.updatedAt === null ? Number.NaN : Date.parse(step.updatedAt);
      if (definition.preparedBy !== undefined && code === undefined) {
        const preparerUpdated = preparer === undefined || preparer.updatedAt === null ? Number.NaN : Date.parse(preparer.updatedAt);
        if (preparer?.status !== "Done" || preparerUpdated > updated) return status("notStarted");
      }
      const fresh = code === undefined && !Number.isNaN(updated) && now.getTime() - updated < staleAfterMs;
      return fresh ? status("inProgress", { polls: "fast" }) : status("needsAttention", { code, unfinished: true });
    }
  }
}

/** "Business details": saved or not (the step's `hasProfile`; the details themselves are never returned). */
export function profileStatus(step: StepView | undefined): StepStatus {
  return step?.hasProfile === true ? status("done") : status("notStarted");
}

/**
 * "Twilio account" of the brand unit `rooftopId` (null: the group), from the dealer's connections: its DealerDynamo-managed Twilio
 * texting connections that are not switched off (a dealer's own account is not this step; that mode has its own steps). None → Not started; Active → Done; AuthFailed → Needs attention (the connection's error, else
 * `twilio-auth-failed`); Draft → Needs attention (`connection-draft`).
 */
export function connectionStatus(connections: readonly Connection[], rooftopId: string | null): StepStatus {
  const own = connections.filter(
    (c) => c.provider === "Twilio" && c.channel === "Sms" && c.ownership === "Platform" && c.rooftopId === rooftopId && c.status !== "Disabled",
  );
  if (own.some((c) => c.status === "Active")) return status("done");
  const failed = own.find((c) => c.status === "AuthFailed");
  if (failed !== undefined) return status("needsAttention", { code: failed.lastError ?? "twilio-auth-failed" });
  if (own.length > 0) return status("needsAttention", { code: "connection-draft" });
  return status("notStarted");
}

/** The provider a channel's dealer-owned account is at: Twilio for texting, SendGrid for email. */
export function providerOf(channel: Channel): "Twilio" | "SendGrid" {
  return channel === "Sms" ? "Twilio" : "SendGrid";
}

/** The code the provider answers when it stops accepting a dealer's keys. */
function authFailedCode(channel: Channel): string {
  return channel === "Sms" ? "twilio-auth-failed" : "sendgrid-auth-failed";
}

/**
 * The unit's dealer-owned connection (bring-your-own) of `channel` (texting by default: Twilio) that is not switched off: the newest
 * Active one, else the newest, as the server picks it (`TwilioProvisioning.UnitConnectionAsync`, `SendGridProvisioning.GroupConnectionAsync`).
 * Undefined when there is none.
 */
export function dealerConnectionOf(connections: readonly Connection[], rooftopId: string | null, channel: Channel = "Sms"): Connection | undefined {
  const provider = providerOf(channel);
  const own = connections.filter(
    (c) => c.provider === provider && c.channel === channel && c.ownership === "Dealer" && c.rooftopId === rooftopId && c.status !== "Disabled",
  );
  const newest = (list: Connection[]) => [...list].sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0];
  return newest(own.filter((c) => c.status === "Active")) ?? newest(own);
}

/** A string member of a connection's config (`accountSid`, `verifiedAccountRef`, `messagingServiceSid`), or undefined. */
export function configValue(connection: Connection | undefined, name: string): string | undefined {
  const config: unknown = connection?.config;
  if (typeof config !== "object" || config === null || !(name in config)) return undefined;
  const value: unknown = (config as Record<string, unknown>)[name];
  return typeof value === "string" && value !== "" ? value : undefined;
}

/**
 * Whether a dealer-owned connection's stored keys were accepted by the provider for its account (what the server's adoption requires):
 * a secret is stored and the account it was verified for (`verifiedAccountRef`) is on record. Twilio: it must be the connection's
 * `accountSid`. SendGrid: the account's id, which only verification records (the connection names no account before).
 */
export function keysVerified(connection: Connection | undefined): boolean {
  if (connection === undefined || connection.secretVersion <= 0) return false;
  if (connection.provider === "SendGrid") return configValue(connection, "verifiedAccountRef") !== undefined;
  return configValue(connection, "accountSid") !== undefined && configValue(connection, "verifiedAccountRef") === configValue(connection, "accountSid");
}

/** Bring-your-own provider account ("Twilio account", "SendGrid account"): Done once the unit has a dealer-owned connection of `channel`. */
export function dealerAccountStatus(connections: readonly Connection[], rooftopId: string | null, channel: Channel = "Sms"): StepStatus {
  return dealerConnectionOf(connections, rooftopId, channel) === undefined ? status("notStarted") : status("done");
}

/**
 * Bring-your-own "Keys", from the unit's dealer-owned connection of `channel`: none or no keys → Not started; the provider stopped
 * accepting the keys (AuthFailed) → Needs attention with the code; keys accepted but the connection not switched on (Draft) → In
 * progress (staff switch it on next; nothing runs by itself, so it is not polled), unless the provider refused them since (its
 * auth-failed code on the Draft connection: Needs attention); keys accepted and Active → Done.
 */
export function dealerKeysStatus(connections: readonly Connection[], rooftopId: string | null, channel: Channel = "Sms"): StepStatus {
  const connection = dealerConnectionOf(connections, rooftopId, channel);
  const refused = authFailedCode(channel);
  if (connection === undefined) return status("notStarted");
  if (connection.status === "AuthFailed") return status("needsAttention", { code: connection.lastError ?? refused });
  if (!keysVerified(connection)) return status("notStarted");
  // A Draft connection whose keys the provider refused since (a list or a check got a 401, or new keys were refused): not ready to switch on.
  if (connection.status === "Draft" && connection.lastError === refused) return status("needsAttention", { code: refused });
  return connection.status === "Active" ? status("done") : status("inProgress");
}

/** How often to re-read while these steps are on screen: 15 s while any runs, 60 s while any only waits, otherwise never. */
export function pollInterval(statuses: readonly StepStatus[]): number | false {
  if (statuses.some((s) => s.polls === "fast")) return fastPollMs;
  if (statuses.some((s) => s.polls === "slow")) return slowPollMs;
  return false;
}

/** The first step in `steps` that is not Done, else undefined. */
export function firstIncomplete<T extends { status: StepStatus }>(steps: readonly T[]): T | undefined {
  return steps.find((s) => s.status.state !== "done");
}

/**
 * An instant in the viewer's own time zone, with the zone named: "10 Dec 2026, 10:00 AM EST". "" for a value that is not a date.
 */
export function formatInstant(value: string | Date | number): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  const parts = new Intl.DateTimeFormat("en-US", { hour: "numeric", minute: "2-digit", hour12: true, timeZoneName: "short" }).formatToParts(date);
  const part = (type: Intl.DateTimeFormatPartTypes) => parts.find((p) => p.type === type)?.value ?? "";
  return `${formatDate(date)}, ${part("hour")}:${part("minute")} ${part("dayPeriod").toUpperCase()} ${part("timeZoneName")}`;
}
