import type { components } from "../../api/schema";
import { timeZoneOptions } from "../dealers/timeZones";
import { areas, genericDefinition, settingDefinition, type SettingArea, type SettingDefinition, type SettingTier } from "./settingCatalog";

export type SettingView = components["schemas"]["SettingView"];
type Entitlement = components["schemas"]["OpsEntitlementView"];
export interface Store {
  id: string;
  name: string;
  timeZone?: string | null | undefined;
}

/** Where a value comes from, as the API says it (`source`). */
export type SourceKind = "default" | "group" | "store" | "clamped" | "unknown";

/** What the row offers: a Change (and, for a store's own value, a Clear), or a note saying why not. */
export type RowAction =
  | { kind: "change"; canClear: boolean }
  | { kind: "note"; text: string; limitsLink?: boolean }
  | { kind: "none" };

export interface SettingRow {
  key: string;
  definition: SettingDefinition;
  known: boolean;
  area: SettingArea | "other";
  view: SettingView;
  source: SourceKind;
  action: RowAction;
}

const numberFormat = new Intl.NumberFormat("en-US");

export function lowerFirst(text: string): string {
  return text.charAt(0).toLowerCase() + text.slice(1);
}

/** "08:00" → "8:00 AM", "21:00" → "9:00 PM"; anything else as it is. */
export function formatTime(value: string): string {
  const match = /^(\d{1,2}):(\d{2})$/.exec(value);
  if (match === null) return value;
  const hours = Number(match[1]);
  const minutes = match[2] ?? "00";
  if (hours > 23) return value;
  const suffix = hours < 12 ? "AM" : "PM";
  const twelve = hours % 12 === 0 ? 12 : hours % 12;
  return `${String(twelve)}:${minutes} ${suffix}`;
}

/** A Windows time zone id in words ("Eastern Time (New York, Toronto)"), or the id itself when it is not in the list. */
export function timeZoneWords(windowsId: string): string {
  return timeZoneOptions.find((o) => o.windowsId === windowsId)?.label ?? windowsId;
}

/** A value as staff read it: "On", "15 minutes", "8:00 AM", the choice's words, or "Not set" (the definition's own words). */
export function formatValue(definition: SettingDefinition, value: string | null): string {
  if (value === null || value === "") return definition.unsetWords ?? "Not set";
  const control = definition.control;
  switch (control.type) {
    case "yesNo":
      return value === "true" ? control.yes : value === "false" ? control.no : value;
    case "number": {
      const n = Number(value);
      if (!Number.isInteger(n)) return value;
      return control.unit === "" ? numberFormat.format(n) : `${numberFormat.format(n)} ${n === 1 ? singular(control.unit) : control.unit}`;
    }
    case "choice":
      return control.options.find((o) => o.value === value)?.label ?? value;
    case "time":
      return formatTime(value);
    case "timeZone":
      return timeZoneWords(value);
    default:
      return value;
  }
}

function singular(unit: string): string {
  if (unit === "hours") return "hour";
  if (unit === "minutes") return "minute";
  if (unit === "texts per minute") return "text per minute";
  return unit;
}

export function sourceKind(source: string): SourceKind {
  switch (source) {
    case "default":
      return "default";
    case "tenant":
      return "group";
    case "rooftop":
      return "store";
    case "entitlement-clamped":
      return "clamped";
    default:
      return "unknown";
  }
}

/** "Default", "Group", the store's name, or the clamp in words. */
export function sourceWords(source: SourceKind, storeName: string | undefined): string {
  switch (source) {
    case "default":
      return "Default";
    case "group":
      return "Group";
    case "store":
      return storeName ?? "This store";
    case "clamped":
      return "Off because it is not in the contract";
    default:
      return "Not known";
  }
}

export function tierWords(definition: SettingDefinition): string {
  switch (definition.tier) {
    case "Dealer":
      return "Dealer can change this";
    case "Operator":
      return "Staff only";
    default:
      return "Set by the platform";
  }
}

/** "the whole group" or the store's name. */
export function levelWords(rooftopId: string | null, stores: readonly Store[]): string {
  if (rooftopId === null) return "the whole group";
  return stores.find((s) => s.id === rooftopId)?.name ?? "this store";
}

/**
 * The rows of the tab at one level (`rooftopId` null for the whole group), in the server's order, each with the definition (or a
 * generic one for an unknown key), where its value comes from, and what can be done with it. Read-only when `readOnly` (a Closed
 * dealer): every row then offers nothing.
 */
export function buildSettingRows(views: readonly SettingView[], rooftopId: string | null, readOnly: boolean): SettingRow[] {
  return views.map((view) => {
    const known = settingDefinition(view.key);
    // The server's tier wins over the console's catalog (the coupling test keeps them equal; a System tier is always read-only here).
    const definition =
      known === undefined ? genericDefinition(view) : isTier(view.editableBy) && view.editableBy !== known.tier ? { ...known, tier: view.editableBy } : known;
    const source = sourceKind(view.source);
    return {
      key: view.key,
      definition,
      known: known !== undefined,
      area: known?.area ?? "other",
      view,
      source,
      action: readOnly ? { kind: "none" } : rowAction(definition, view, source, rooftopId),
    };
  });
}

function isTier(value: string): value is SettingTier {
  return value === "Dealer" || value === "Operator" || value === "System";
}

function rowAction(definition: SettingDefinition, view: SettingView, source: SourceKind, rooftopId: string | null): RowAction {
  if (definition.scope === "Rooftop" && rooftopId === null) return { kind: "note", text: "Set for each store: choose a store above." };
  if (definition.scope === "Tenant" && rooftopId !== null) return { kind: "note", text: "Set for the whole group." };
  if (definition.tier === "System") return { kind: "note", text: "Set by the platform. It cannot be changed here." };
  if (source === "clamped") return { kind: "note", text: "Not in the contract.", limitsLink: true };
  if (definition.control.type === "readOnly") return { kind: "note", text: definition.control.note };
  if (!view.editable) return { kind: "note", text: "It cannot be changed here." };
  return { kind: "change", canClear: rooftopId !== null && source === "store" };
}

/** The rows grouped by area, in the areas' order, leaving out empty areas. */
export function rowsByArea(rows: readonly SettingRow[]): { area: SettingArea | "other"; title: string; rows: SettingRow[] }[] {
  return areas
    .map(({ area, title }) => ({ area, title, rows: rows.filter((r) => r.area === area) }))
    .filter((group) => group.rows.length > 0);
}

/** "8:00 AM (the group value)" or "8:00 AM (the default)" for an inherited value; the value alone for the level's own. */
export function currentWords(row: SettingRow, rooftopId: string | null): string {
  const value = formatValue(row.definition, row.view.value);
  if (rooftopId === null) return row.source === "default" ? `${value} (the default)` : value;
  if (row.source === "group") return `${value} (the group value)`;
  if (row.source === "default") return `${value} (the default)`;
  return value;
}

/**
 * The sentence above Save: "Sending starts for Example North Store changes from 8:00 AM (the group value) to 9:00 AM, as the store's
 * own value." Undefined until a valid new value is typed.
 */
export function changeSentence(row: SettingRow, rooftopId: string | null, stores: readonly Store[], value: string | undefined): string | undefined {
  if (value === undefined) return undefined;
  const level = levelWords(rooftopId, stores);
  const from = currentWords(row, rooftopId);
  const to = formatValue(row.definition, value);
  const own = rooftopId !== null && row.source !== "store" ? ", as the store's own value" : "";
  const keep = rooftopId === null && row.definition.scope === "Both" ? " Stores with their own value keep it." : "";
  return `${row.definition.name} for ${level} changes from ${from} to ${to}${own}.${keep}`;
}

/**
 * The sentence of a clear: "Example North Store's own value (9:00 AM) is removed. The store then follows the group value: 8:00 AM."
 * `fallback` is the setting's row at the group level (what the store will follow), or undefined when it could not be read.
 */
export function clearSentence(row: SettingRow, storeName: string, fallback: SettingView | undefined): string {
  const own = formatValue(row.definition, row.view.value);
  const first = `${storeName}'s own value (${own}) is removed.`;
  if (fallback === undefined) return `${first} The store then follows the group value, or the default when the group has none.`;
  const value = formatValue(row.definition, fallback.value);
  return sourceKind(fallback.source) === "group"
    ? `${first} The store then follows the group value: ${value}.`
    : `${first} The store then follows the default: ${value}.`;
}

const consentKey = "sms.allowThirdPartyLeadConsent";

/** Whether the third-party consent override is in force now: for the whole group, for some stores only, or not at all. */
export function consentLimitState(entitlements: readonly Entitlement[]): "group" | "someStores" | "off" {
  const current = entitlements.filter((e) => e.key === consentKey && e.state === "current");
  const group = current.find((e) => e.rooftopId === null);
  if (group?.value === "true") return "group";
  return current.some((e) => e.rooftopId !== null && e.value === "true") ? "someStores" : "off";
}
