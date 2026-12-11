import type { components } from "../../api/schema";
import { formatUtcDate } from "../../app/dates";
import { limitDefinition, limitKeys, type Channel, type LimitDefinition } from "./limitCatalog";

export type Entitlement = components["schemas"]["OpsEntitlementView"];
/**
 * The fields of a contract period that resolving a value reads (`valueAt`): the staff console's `Entitlement` and the dealer area's
 * `AdminEntitlementView` both have them.
 */
export type EntitlementPeriod = Pick<Entitlement, "key" | "value" | "rooftopId" | "effectiveFrom" | "effectiveTo">;
/**
 * A period with its state ("current", "future", "past"): the staff console's `Entitlement` (the server's state), or the dealer area's
 * `AdminEntitlementView` with the state worked out by `periodState` from the injected clock.
 */
export type StatefulPeriod = EntitlementPeriod & Pick<Entitlement, "state">;
export type PeriodState = "current" | "future" | "past";
export type RooftopUsage = components["schemas"]["OpsRooftopUsage"];
export type UsageView = components["schemas"]["AdminUsageView"];
export type Connection = components["schemas"]["OpsConnectionView"];

export interface Store {
  id: string;
  name: string;
}

/** Threshold words: "warn" from 80% of the allowance, "bad" from 100%; never for a dealer-owned channel or no limit. */
export type UsageLevel = "ok" | "warn" | "bad";

/** One store's (or the no-store row's) use of a monthly allowance this month. */
export interface UsageLine {
  rooftopId: string | null;
  /** The store's name, or "Not tied to a store". */
  label: string;
  units: number;
  /** The allowance in effect for this line, or null when there is no limit. */
  allowance: number | null;
  /** Rounded down; undefined when there is no limit (or an allowance of 0, which means no limit). */
  percent: number | undefined;
  level: UsageLevel;
  /** The dealer's own provider account: usage is counted but never blocks. */
  dealerOwned: boolean;
  /** The first day of the month the figures are for ("2026-12-01"), in the store's time zone. */
  periodStart: string;
  /** When the dealer's administrators were warned for the threshold this line is at (100% first, else 80%), if they were. */
  warnedAt: string | null;
}

/** A row of a limits table: the value in effect for one key at one level (the whole group or one store). */
export interface LimitRow<E extends StatefulPeriod = Entitlement> {
  /** Unique: the key and the level. */
  id: string;
  key: string;
  /** Undefined for a key the console does not know (shown under "Other" with its raw key). */
  definition: LimitDefinition | undefined;
  /** Null for the whole group. */
  rooftopId: string | null;
  appliesTo: string;
  /** The value in effect, as the API writes it ("true", "10000"), or the default. */
  value: string;
  /** The period in effect at this level; undefined when the default (or nothing, for an unknown key) applies. */
  period: E | undefined;
  /** For a monthly allowance: one line per store this row governs, and the no-store line when it has usage. */
  usage: UsageLine[];
}

export interface LimitTables<E extends StatefulPeriod = Entitlement> {
  texting: LimitRow<E>[];
  email: LimitRow<E>[];
  allowance: LimitRow<E>[];
  other: LimitRow<E>[];
}

const numberFormat = new Intl.NumberFormat("en-US");

/** "Monthly text allowance" → "monthly text allowance" (for "Change ..."). */
export function lowerFirst(text: string): string {
  return text.charAt(0).toLowerCase() + text.slice(1);
}

/** 8214 → "8,214". */
export function formatNumber(value: number): string {
  return numberFormat.format(value);
}

const monthNames = [
  "January",
  "February",
  "March",
  "April",
  "May",
  "June",
  "July",
  "August",
  "September",
  "October",
  "November",
  "December",
] as const;

/** "2026-12-01" → "December 2026"; "" when it is not a date. */
export function formatMonth(periodStart: string): string {
  const match = /^(\d{4})-(\d{2})-\d{2}/.exec(periodStart);
  if (match === null) return "";
  return `${monthNames[Number(match[2]) - 1] ?? ""} ${match[1] ?? ""}`.trim();
}

export const wholeGroup = "Whole group";
export const noStoreLabel = "Not tied to a store";

/** "Whole group", the store's name, or "Store no longer listed" for a store id the dealer's list does not have. */
export function appliesToLabel(rooftopId: string | null, stores: readonly Store[]): string {
  if (rooftopId === null) return wholeGroup;
  return stores.find((s) => s.id.toLowerCase() === rooftopId.toLowerCase())?.name ?? "Store no longer listed";
}

/** A value in words: "Yes", "10,000 texts", "No limit", "Managed by DealerDynamo"; the raw value for a key the console does not know. */
export function formatValue(definition: LimitDefinition | undefined, value: string): string {
  if (definition === undefined) return value === "" ? "Not set" : value;
  if (definition.kind === "yesNo") {
    if (value === "true") return definition.yes ?? "Yes";
    if (value === "false") return definition.no ?? "No";
    return value;
  }
  const count = Number(value);
  if (!Number.isInteger(count)) return value;
  if (definition.allowance !== undefined) {
    return count === 0 ? "No limit" : `${formatNumber(count)} ${definition.allowance.unit}`;
  }
  return formatNumber(count);
}

/** Whether a period is empty (ended at its own start: a cancelled scheduled change). Empty periods apply to no instant. */
function isEmpty(period: EntitlementPeriod): boolean {
  return period.effectiveTo !== null && Date.parse(period.effectiveTo) <= Date.parse(period.effectiveFrom);
}

/**
 * A period's state at `now`, by the server's rule for the staff list (`OpsSettingsEndpoints`): "future" before its start, "past" from
 * its end, else "current". For the dealer area, whose periods come without a state. (An empty period is "future" or "past" here; the
 * tables and the scheduled list leave empty periods out either way.)
 */
export function periodState(period: EntitlementPeriod, now: Date): PeriodState {
  const at = now.getTime();
  if (at < Date.parse(period.effectiveFrom)) return "future";
  if (period.effectiveTo !== null && at >= Date.parse(period.effectiveTo)) return "past";
  return "current";
}

const sameLevel = (a: string | null, b: string | null) => (a ?? "").toLowerCase() === (b ?? "").toLowerCase();

function currentAt<E extends StatefulPeriod>(entitlements: readonly E[], key: string, rooftopId: string | null): E | undefined {
  return entitlements.find((e) => e.key === key && e.state === "current" && sameLevel(e.rooftopId, rooftopId) && !isEmpty(e));
}

/** A usage view's figures, as both consoles read them. */
export interface UsageFigures {
  /** The units sent this month (0 for a value that is not a number, never below 0). */
  units: number;
  /** The allowance, or null when there is none to measure against (unlimited, not set, 0, or unreadable). */
  allowance: number | null;
  /** Of the allowance, rounded down; undefined without an allowance. */
  percent: number | undefined;
}

/** The figures of one usage view: the units, the allowance (if there is one to measure against) and the percentage, rounded down. */
export function usageFigures(view: Pick<UsageView, "units" | "allowance" | "unlimited">): UsageFigures {
  const units = Number.isFinite(view.units) ? Math.max(view.units, 0) : 0;
  const allowance = view.unlimited || view.allowance === null || view.allowance <= 0 ? null : view.allowance;
  const percent = allowance === null ? undefined : Math.floor((units * 100) / allowance);
  return { units, allowance, percent };
}

function usageLine(usage: readonly RooftopUsage[], channel: Channel, rooftopId: string | null, label: string): UsageLine | undefined {
  const view = usage.find((u) => sameLevel(u.rooftopId, rooftopId))?.usage.find((v) => v.channel === channel);
  if (view === undefined) return undefined;
  const { units, allowance, percent } = usageFigures(view);
  const dealerOwned = allowance !== null && !view.blocksAtAllowance;
  const level: UsageLevel = dealerOwned || percent === undefined ? "ok" : percent >= 100 ? "bad" : percent >= 80 ? "warn" : "ok";
  const warnedAt = level === "bad" ? (view.crossed100At ?? view.crossed80At) : level === "warn" ? view.crossed80At : null;
  return { rooftopId, label, units, allowance, percent, level, dealerOwned, periodStart: view.periodStart, warnedAt };
}

/**
 * The three tables of the mockup (texting, email, at the allowance) plus "Other" for keys the console does not know. For each known
 * key: the whole-group row (the period in effect, or the default), then one row per store that has its own period in effect. A
 * monthly allowance carries usage lines: a store row its store's; the whole-group row every store without its own period, and the
 * usage not tied to a store when there is any.
 */
export function buildLimitTables<E extends StatefulPeriod>(
  entitlements: readonly E[],
  stores: readonly Store[],
  usage: readonly RooftopUsage[],
): LimitTables<E> {
  const tables: LimitTables<E> = { texting: [], email: [], allowance: [], other: [] };
  const storeOrder = (id: string | null) => stores.findIndex((s) => sameLevel(s.id, id));

  const rowsFor = (key: string, definition: LimitDefinition | undefined): LimitRow<E>[] => {
    const group = currentAt(entitlements, key, null);
    const overrides = entitlements
      .filter((e) => e.key === key && e.rooftopId !== null && e.state === "current" && !isEmpty(e))
      .sort((a, b) => storeOrder(a.rooftopId) - storeOrder(b.rooftopId));
    const rows: LimitRow<E>[] = [];
    if (definition !== undefined || group !== undefined || overrides.length === 0) {
      rows.push({
        id: `${key}|group`,
        key,
        definition,
        rooftopId: null,
        appliesTo: wholeGroup,
        value: group?.value ?? definition?.defaultValue ?? "",
        period: group,
        usage: [],
      });
    }
    for (const period of overrides) {
      rows.push({
        id: `${key}|${period.rooftopId ?? ""}`,
        key,
        definition,
        rooftopId: period.rooftopId,
        appliesTo: appliesToLabel(period.rooftopId, stores),
        value: period.value,
        period,
        usage: [],
      });
    }
    const channel = definition?.allowance?.channel;
    if (channel !== undefined) {
      for (const row of rows) {
        if (row.rooftopId !== null) {
          const line = usageLine(usage, channel, row.rooftopId, row.appliesTo);
          if (line !== undefined) row.usage.push(line);
          continue;
        }
        for (const store of stores) {
          if (overrides.some((o) => sameLevel(o.rooftopId, store.id))) continue;
          const line = usageLine(usage, channel, store.id, store.name);
          if (line !== undefined) row.usage.push(line);
        }
        const unattached = usageLine(usage, channel, null, noStoreLabel);
        if (unattached !== undefined && unattached.units > 0) row.usage.push(unattached);
      }
    }
    return rows;
  };

  for (const key of limitKeys) {
    const definition = limitDefinition(key);
    if (definition === undefined) continue;
    tables[definition.group].push(...rowsFor(key, definition));
  }
  const unknown = [...new Set(entitlements.map((e) => e.key))].filter((key) => limitDefinition(key) === undefined).sort();
  for (const key of unknown) tables.other.push(...rowsFor(key, undefined));
  return tables;
}

/** A store at or over 80% of its allowance, and the row whose value governs it (its own, else the whole group's). */
export interface UsageWarning {
  channel: Channel;
  line: UsageLine;
  row: LimitRow;
}

/** Every usage line at 80% or more, with the row that governs it, texting first. Dealer-owned and unlimited lines never warn. */
export function usageWarnings(tables: LimitTables): UsageWarning[] {
  const warnings: UsageWarning[] = [];
  for (const row of [...tables.texting, ...tables.email]) {
    const channel = row.definition?.allowance?.channel;
    if (channel === undefined) continue;
    for (const line of row.usage) if (line.level !== "ok") warnings.push({ channel, line, row });
  }
  return warnings;
}

/** The future periods (scheduled changes), soonest first. Cancelled ones (ended at their start) are not listed. */
export function scheduledChanges<E extends StatefulPeriod>(entitlements: readonly E[]): E[] {
  return entitlements
    .filter((e) => e.state === "future" && !isEmpty(e))
    .sort((a, b) => Date.parse(a.effectiveFrom) - Date.parse(b.effectiveFrom) || a.key.localeCompare(b.key));
}

/**
 * "Monthly text allowance changes to 15,000 texts for the whole group on 1 Jan 2027." Dates by `formatDay` (default: the UTC date, the
 * staff list's rule; the dealer area passes `formatPeriodDate`), and the store's name by `levelOf` (default: `appliesToLabel`).
 */
export function scheduledChangeText(
  period: EntitlementPeriod,
  stores: readonly Store[],
  formatDay: (value: string) => string = formatUtcDate,
  levelOf: (rooftopId: string, stores: readonly Store[]) => string = appliesToLabel,
): string {
  const definition = limitDefinition(period.key);
  const label = definition?.label ?? period.key;
  const level = period.rooftopId === null ? "the whole group" : levelOf(period.rooftopId, stores);
  const until = period.effectiveTo === null ? "" : `, until ${formatDay(period.effectiveTo)}`;
  return `${label} changes to ${formatValue(definition, period.value)} for ${level} on ${formatDay(period.effectiveFrom)}${until}.`;
}

/**
 * How one change is written, so a change is always ONE write:
 * - `replace`: a period of this key at this level covers the start: `replaceEntitlement` on it (the server ends it at the start and
 *   grants the new value from there in one step, keeping its end).
 * - `grant`: no period covers the start (the default or the group value applies there): `grantEntitlement`, ending where the next
 *   period at this level starts, if any, so it never overlaps a scheduled change.
 * - `startsThen`: a period at this level starts exactly then (a scheduled change): it must be cancelled first.
 */
export type ChangePlan = { kind: "replace"; period: Entitlement } | { kind: "grant"; effectiveTo: string | null } | { kind: "startsThen"; period: Entitlement };

export function planChange(entitlements: readonly Entitlement[], key: string, rooftopId: string | null, start: string): ChangePlan {
  const at = Date.parse(start);
  const periods = entitlements.filter((e) => e.key === key && sameLevel(e.rooftopId, rooftopId) && !isEmpty(e));
  const startsThen = periods.find((e) => Date.parse(e.effectiveFrom) === at);
  if (startsThen !== undefined) return { kind: "startsThen", period: startsThen };
  const covering = periods.find(
    (e) => Date.parse(e.effectiveFrom) < at && (e.effectiveTo === null || at < Date.parse(e.effectiveTo)),
  );
  if (covering !== undefined) return { kind: "replace", period: covering };
  const next = periods.filter((e) => Date.parse(e.effectiveFrom) > at).sort((a, b) => Date.parse(a.effectiveFrom) - Date.parse(b.effectiveFrom))[0];
  return { kind: "grant", effectiveTo: next?.effectiveFrom ?? null };
}

/**
 * Whether the channel has any connection, switched off or not (the coordinator's ruling: the brief's "any connection"). The server
 * lets the connection decide the mode once one that is not switched off exists; a switched-off one still decides whether it may be
 * switched back on, so the account row is locked for any connection.
 */
export function channelHasConnection(connections: readonly Connection[], channel: Channel): boolean {
  return connections.some((c) => c.channel === channel);
}

/** The periods of `key` at one level (null: the whole group) that apply to some instant (not cancelled). */
function periodsAt<E extends EntitlementPeriod>(entitlements: readonly E[], key: string, rooftopId: string | null): E[] {
  return entitlements.filter((e) => e.key === key && sameLevel(e.rooftopId, rooftopId) && !isEmpty(e));
}

function covering<E extends EntitlementPeriod>(periods: readonly E[], at: number): E | undefined {
  return periods.find((e) => Date.parse(e.effectiveFrom) <= at && (e.effectiveTo === null || at < Date.parse(e.effectiveTo)));
}

/**
 * The value of `key` in effect at `rooftopId` (null: the whole group) at the instant `at`, as the server resolves it: the store's own
 * period, then the whole group's, then the catalog default ("" for a key the console does not know).
 */
export function valueAt(entitlements: readonly EntitlementPeriod[], key: string, rooftopId: string | null, at: string): string {
  const instant = Date.parse(at);
  const own = rooftopId === null ? undefined : covering(periodsAt(entitlements, key, rooftopId), instant);
  const group = covering(periodsAt(entitlements, key, null), instant);
  return own?.value ?? group?.value ?? limitDefinition(key)?.defaultValue ?? "";
}

/** The period of the same key and level that ends exactly where `scheduled` starts: the one a cancel extends back over it. */
export function periodBefore(entitlements: readonly Entitlement[], scheduled: Entitlement): Entitlement | undefined {
  const start = Date.parse(scheduled.effectiveFrom);
  return periodsAt(entitlements, scheduled.key, scheduled.rooftopId).find(
    (e) => e.id !== scheduled.id && e.effectiveTo !== null && Date.parse(e.effectiveTo) === start && Date.parse(e.effectiveFrom) < start,
  );
}

/** "the whole group" or the store's name. */
export function levelWords(rooftopId: string | null, stores: readonly Store[]): string {
  return rooftopId === null ? "the whole group" : appliesToLabel(rooftopId, stores);
}

/**
 * What cancelling `scheduled` leaves in place, in words, from the list as read: "The current value of 10,000 texts for the whole group
 * will continue after 1 Jan 2027." when a period ends where it starts (the cancel extends it), else what applies from its date.
 */
export function cancelOutcome(entitlements: readonly Entitlement[], scheduled: Entitlement, stores: readonly Store[]): string {
  const before = periodBefore(entitlements, scheduled);
  return before === undefined
    ? nothingBeforeOutcome(entitlements, scheduled, stores)
    : extendedOutcome({ ...before, effectiveTo: scheduled.effectiveTo }, scheduled.effectiveFrom, stores);
}

/**
 * What applies from a cancelled change's date when no period ended there: for a store, the whole group's value then ("stays on the
 * whole group's value (10,000 texts)"), for the whole group, the default.
 */
export function nothingBeforeOutcome(entitlements: readonly Entitlement[], scheduled: Entitlement, stores: readonly Store[]): string {
  const definition = limitDefinition(scheduled.key);
  const date = formatUtcDate(scheduled.effectiveFrom);
  const level = levelWords(scheduled.rooftopId, stores);
  if (scheduled.rooftopId !== null) {
    const group = formatValue(definition, valueAt(entitlements, scheduled.key, null, scheduled.effectiveFrom));
    return `From ${date} ${level} stays on the whole group's value (${group}).`;
  }
  return `From ${date} ${level} stays on the default (${formatValue(definition, definition?.defaultValue ?? "")}).`;
}

/**
 * "The current value of 10,000 texts for the whole group will continue after 1 Jan 2027." (", until 1 Mar 2027" when it now has an
 * end) for the period a cancel extends over the cancelled change, given with its end after the cancel.
 */
export function extendedOutcome(before: Entitlement, after: string, stores: readonly Store[]): string {
  const value = `${formatValue(limitDefinition(before.key), before.value)} for ${levelWords(before.rooftopId, stores)}`;
  const which = before.state === "current" ? `The current value of ${value}` : `The value before it, ${value},`;
  const until = before.effectiveTo === null ? "" : `, until ${formatUtcDate(before.effectiveTo)}`;
  return `${which} will continue after ${formatUtcDate(after)}${until}.`;
}

export interface SummaryInput {
  entitlements: readonly Entitlement[];
  key: string;
  definition: LimitDefinition;
  dealerName: string;
  stores: readonly Store[];
  rooftopId: string | null;
  /** The new value as the API takes it, or undefined while what is typed is not a valid value. */
  value: string | undefined;
  /** The start instant, or undefined while no valid later date is chosen. */
  start: string | undefined;
  startsToday: boolean;
}

/** What Save will do: the sentence shown above Save, whether it may be sent, and the write that sentence describes. */
export interface ChangeDescription {
  text: string;
  /** False when nothing may be sent: a scheduled change starts exactly then, or the value is the one already in effect. */
  sendable: boolean;
  plan: ChangePlan;
}

/**
 * Exactly what Save will do, in one or two sentences: "Changes the monthly text allowance for Harbor Motors (whole group) from 10,000
 * texts to 15,000 texts, starting 1 Jan 2027, until 1 Feb 2027, when the scheduled change to 20,000 texts starts." Undefined while
 * the value or the date is not valid yet. Save computes it again from a fresh read at the real instant and sends only when the
 * sentence is the one on screen, so what is sent is always what was shown.
 */
export function describeChange(input: SummaryInput): ChangeDescription | undefined {
  const { entitlements, key, definition, dealerName, stores, rooftopId, value, start, startsToday } = input;
  if (value === undefined || start === undefined) return undefined;
  const plan = planChange(entitlements, key, rooftopId, start);
  if (plan.kind === "startsThen") {
    return {
      text: `A scheduled change to this limit already starts on ${formatUtcDate(start)}. Cancel it under Scheduled changes first, or choose another date.`,
      sendable: false,
      plan,
    };
  }
  const level = rooftopId === null ? "whole group" : appliesToLabel(rooftopId, stores);
  const current = valueAt(entitlements, key, rooftopId, start);
  const from = formatValue(definition, current);
  const to = formatValue(definition, value);
  if (current === value) {
    const when = startsToday ? "the current value" : `the value on ${formatUtcDate(start)}`;
    return { text: `This is the same as ${when} for ${dealerName} (${level}): ${from}. Nothing would change.`, sendable: false, plan };
  }
  const when = startsToday ? "starting today" : `starting ${formatUtcDate(start)}`;
  const end = plan.kind === "grant" ? plan.effectiveTo : plan.period.effectiveTo;
  let until = "";
  if (end !== null) {
    const next = periodsAt(entitlements, key, rooftopId).find((e) => Date.parse(e.effectiveFrom) === Date.parse(end));
    until = next === undefined ? `, until ${formatUtcDate(end)}` : `, until ${formatUtcDate(end)}, when the scheduled change to ${formatValue(definition, next.value)} starts`;
  }
  const sentence = `Changes the ${lowerFirst(definition.label)} for ${dealerName} (${level}) from ${from} to ${to}, ${when}${until}.`;
  const text =
    definition.allowance !== undefined && value === "0"
      ? `${sentence} 0 removes the limit: ${definition.allowance.unit} will never stop at an allowance.`
      : sentence;
  return { text, sendable: true, plan };
}

/** The sentence alone (see `describeChange`). */
export function changeSummary(input: SummaryInput): string | undefined {
  return describeChange(input)?.text;
}
