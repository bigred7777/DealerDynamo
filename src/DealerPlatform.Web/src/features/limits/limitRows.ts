import type { components } from "../../api/schema";
import { formatUtcDate } from "../../app/dates";
import { limitDefinition, limitKeys, type Channel, type LimitDefinition } from "./limitCatalog";

export type Entitlement = components["schemas"]["OpsEntitlementView"];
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
export interface LimitRow {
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
  period: Entitlement | undefined;
  /** For a monthly allowance: one line per store this row governs, and the no-store line when it has usage. */
  usage: UsageLine[];
}

export interface LimitTables {
  texting: LimitRow[];
  email: LimitRow[];
  allowance: LimitRow[];
  other: LimitRow[];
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
  if (definition === undefined) return value;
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
function isEmpty(period: Entitlement): boolean {
  return period.effectiveTo !== null && Date.parse(period.effectiveTo) <= Date.parse(period.effectiveFrom);
}

const sameLevel = (a: string | null, b: string | null) => (a ?? "").toLowerCase() === (b ?? "").toLowerCase();

function currentAt(entitlements: readonly Entitlement[], key: string, rooftopId: string | null): Entitlement | undefined {
  return entitlements.find((e) => e.key === key && e.state === "current" && sameLevel(e.rooftopId, rooftopId) && !isEmpty(e));
}

function usageLine(usage: readonly RooftopUsage[], channel: Channel, rooftopId: string | null, label: string): UsageLine | undefined {
  const view = usage.find((u) => sameLevel(u.rooftopId, rooftopId))?.usage.find((v) => v.channel === channel);
  if (view === undefined) return undefined;
  const units = Number.isFinite(view.units) ? Math.max(view.units, 0) : 0;
  const allowance = view.unlimited || view.allowance === null || view.allowance <= 0 ? null : view.allowance;
  const dealerOwned = allowance !== null && !view.blocksAtAllowance;
  const percent = allowance === null ? undefined : Math.floor((units * 100) / allowance);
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
export function buildLimitTables(entitlements: readonly Entitlement[], stores: readonly Store[], usage: readonly RooftopUsage[]): LimitTables {
  const tables: LimitTables = { texting: [], email: [], allowance: [], other: [] };
  const storeOrder = (id: string | null) => stores.findIndex((s) => sameLevel(s.id, id));

  const rowsFor = (key: string, definition: LimitDefinition | undefined): LimitRow[] => {
    const group = currentAt(entitlements, key, null);
    const overrides = entitlements
      .filter((e) => e.key === key && e.rooftopId !== null && e.state === "current" && !isEmpty(e))
      .sort((a, b) => storeOrder(a.rooftopId) - storeOrder(b.rooftopId));
    const rows: LimitRow[] = [];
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
export function scheduledChanges(entitlements: readonly Entitlement[]): Entitlement[] {
  return entitlements
    .filter((e) => e.state === "future" && !isEmpty(e))
    .sort((a, b) => Date.parse(a.effectiveFrom) - Date.parse(b.effectiveFrom) || a.key.localeCompare(b.key));
}

/** "Monthly text allowance changes to 15,000 texts for the whole group on 1 Jan 2027." */
export function scheduledChangeText(period: Entitlement, stores: readonly Store[]): string {
  const definition = limitDefinition(period.key);
  const label = definition?.label ?? period.key;
  const level = period.rooftopId === null ? "the whole group" : appliesToLabel(period.rooftopId, stores);
  const until = period.effectiveTo === null ? "" : `, until ${formatUtcDate(period.effectiveTo)}`;
  return `${label} changes to ${formatValue(definition, period.value)} for ${level} on ${formatUtcDate(period.effectiveFrom)}${until}.`;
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
