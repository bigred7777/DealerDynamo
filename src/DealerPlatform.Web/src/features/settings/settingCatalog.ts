/**
 * What the staff console knows about each dealer setting. `GET /ops/tenants/{id}/settings` sends keys, types and values only (no
 * names, descriptions or limits), so the words and limits live here, taken from the server's catalog
 * (src/DealerPlatform.Settings/SettingsCatalog.cs) and the staff and CRM operations guides. `config/settingKeys.test.ts` reads the
 * server's catalog and fails when a key is added, removed or retyped there, or when a default, level, tier or limit differs.
 *
 * The server's names, exactly: types `String`, `Int`, `Bool`, `TimeOfDay`, `Enum`, `Email`, `PostalAddress`; levels (scope)
 * `Tenant` (the whole group only), `Rooftop` (each store only), `Both`; tiers (editableBy) `Dealer`, `Operator` (staff only), `System`.
 */

export type ServerType = "String" | "Int" | "Bool" | "TimeOfDay" | "Enum" | "Email" | "PostalAddress";
export type SettingScope = "Tenant" | "Rooftop" | "Both";
export type SettingTier = "Dealer" | "Operator" | "System";
export type SettingArea = "hours" | "texting" | "email" | "campaigns" | "leads" | "business";

/** How a value is shown and edited. */
export type SettingControl =
  | { type: "yesNo"; yes: string; no: string }
  | { type: "number"; min: number; max: number; unit: string }
  | { type: "choice"; options: readonly { value: string; label: string }[] }
  | { type: "text"; maxLength: number; multiline: boolean }
  /** A time of day, "HH:mm", in the store's time zone. `role` says which end of the sending window it is (the server's bounds). */
  | { type: "time"; earliest: string; latest: string; role: "start" | "end" | "any" }
  | { type: "timeZone" }
  /** Shown, never changed here. `shownAs: "chosen"` shows "Chosen" or the unset words instead of the raw value (an id). */
  | { type: "readOnly"; note: string; shownAs?: "chosen" };

export interface SettingDefinition {
  key: string;
  area: SettingArea;
  name: string;
  description: string;
  serverType: ServerType;
  scope: SettingScope;
  tier: SettingTier;
  /** The server's default (catalog), or null when unset. */
  defaultValue: string | null;
  /** What "not set" means for this setting, when it has no default. */
  unsetWords?: string;
  control: SettingControl;
  /** The description in the dealer's own voice, where `description` is written for staff (the dealer area shows this instead). */
  dealerDescription?: string;
  /** For a setting the dealer area shows read-only although the dealer's tier may change it: why, in the dealer's voice. */
  dealerNote?: string;
}

/** The longest value of any setting (SettingsCatalog.MaxValueLength), after trimming. */
export const maxValueLength = 500;

export const areas: readonly { area: SettingArea | "other"; title: string }[] = [
  { area: "hours", title: "Sending hours" },
  { area: "texting", title: "Texting" },
  { area: "email", title: "Email" },
  { area: "campaigns", title: "Campaigns" },
  { area: "leads", title: "Leads and appointments" },
  { area: "business", title: "Business details" },
  { area: "other", title: "Other" },
];

export const settingCatalog: readonly SettingDefinition[] = [
  {
    key: "QuietHoursStart",
    area: "hours",
    name: "Sending starts",
    description:
      "Texts, and automated and marketing email, are sent only from this time in the store's time zone, and never outside the allowed hours in the customer's own time zone (from their phone number). It can only narrow 8:00 AM to 9:00 PM.",
    serverType: "TimeOfDay",
    scope: "Both",
    tier: "Dealer",
    defaultValue: "08:00",
    control: { type: "time", earliest: "08:00", latest: "21:00", role: "start" },
  },
  {
    key: "QuietHoursEnd",
    area: "hours",
    name: "Sending ends",
    description:
      "Texts, and automated and marketing email, stop at this time in the store's time zone until the next day's start, and are never sent outside the allowed hours in the customer's own time zone (from their phone number). It can only narrow 8:00 AM to 9:00 PM.",
    serverType: "TimeOfDay",
    scope: "Both",
    tier: "Dealer",
    defaultValue: "21:00",
    control: { type: "time", earliest: "08:00", latest: "21:00", role: "end" },
  },
  {
    key: "PostalAddress",
    area: "business",
    name: "Postal address",
    description: "Printed in the footer of every marketing and sales-process email. Email campaigns cannot be scheduled without it.",
    serverType: "PostalAddress",
    scope: "Both",
    tier: "Dealer",
    defaultValue: null,
    unsetWords: "Not set",
    control: { type: "text", maxLength: maxValueLength, multiline: true },
  },
  {
    key: "CampaignAudienceScope",
    area: "campaigns",
    name: "Campaign audience",
    description: "Who a marketing campaign can reach: only the customers of the stores the person scheduling it works at, or the whole group's customers.",
    serverType: "Enum",
    scope: "Tenant",
    tier: "Operator",
    defaultValue: "OwnStores",
    control: {
      type: "choice",
      options: [
        { value: "OwnStores", label: "Customers of the scheduler's own stores" },
        { value: "Group", label: "The whole group's customers" },
      ],
    },
  },
  {
    key: "AppointmentReminderHours",
    area: "leads",
    name: "Appointment reminder",
    description: "How long before an appointment the customer is reminded.",
    serverType: "Int",
    scope: "Both",
    tier: "Dealer",
    defaultValue: "24",
    control: { type: "number", min: 1, max: 720, unit: "hours" },
  },
  {
    key: "AppointmentReminderTemplateId",
    area: "leads",
    name: "Appointment reminder message",
    description: "The message template the reminder uses.",
    serverType: "String",
    scope: "Both",
    tier: "Dealer",
    defaultValue: null,
    unsetWords: "Not chosen",
    control: { type: "readOnly", note: "Chosen in the dealer's own area.", shownAs: "chosen" },
    dealerNote: "You will choose this with your message templates.",
  },
  {
    key: "LeadResponseSlaMinutes",
    area: "leads",
    name: "Lead response target",
    description: "How quickly a new lead should get its first response. Reports measure response times against it.",
    serverType: "Int",
    scope: "Both",
    tier: "Dealer",
    defaultValue: "15",
    control: { type: "number", min: 1, max: 10080, unit: "minutes" },
  },
  {
    key: "TimeZone",
    area: "business",
    name: "Time zone",
    description: "Sending hours, reminders and the monthly usage count follow it. A store without one cannot send.",
    serverType: "String",
    scope: "Both",
    tier: "Operator",
    defaultValue: null,
    unsetWords: "Not set",
    control: { type: "timeZone" },
  },
  {
    key: "email.senderDisplayName",
    area: "email",
    name: "Email sender name",
    description: "The name customers see as the sender of the store's email.",
    serverType: "String",
    scope: "Rooftop",
    tier: "Dealer",
    defaultValue: null,
    unsetWords: "Not set",
    control: { type: "text", maxLength: 100, multiline: false },
  },
  {
    key: "sms.senderName",
    area: "texting",
    name: "Texting sender name",
    description: "The business name in the answer to a HELP text.",
    serverType: "String",
    scope: "Both",
    tier: "Dealer",
    defaultValue: null,
    unsetWords: "Not set",
    control: { type: "text", maxLength: 50, multiline: false },
  },
  {
    key: "sms.campaignRatePerMinute",
    area: "campaigns",
    name: "Campaign texting speed",
    description: "The most campaign texts the store sends per minute. It can only slow campaigns down, never beyond what the texting account allows.",
    serverType: "Int",
    scope: "Rooftop",
    tier: "Dealer",
    defaultValue: null,
    unsetWords: "Not set (as fast as the texting account allows)",
    control: { type: "number", min: 1, max: 6000, unit: "texts per minute" },
  },
  {
    key: "sms.enabled",
    area: "texting",
    name: "Texting",
    description: "The dealer's own switch for texting at the store. It only has an effect while texting is in the contract.",
    dealerDescription: "Your own switch for texting at the store. It only has an effect while texting is in your contract.",
    serverType: "Bool",
    scope: "Rooftop",
    tier: "Dealer",
    defaultValue: "true",
    control: { type: "yesNo", yes: "On", no: "Off" },
  },
  {
    key: "email.enabled",
    area: "email",
    name: "Email",
    description: "The dealer's own switch for email at the store. It only has an effect while email is in the contract.",
    dealerDescription: "Your own switch for email at the store. It only has an effect while email is in your contract.",
    serverType: "Bool",
    scope: "Rooftop",
    tier: "Dealer",
    defaultValue: "true",
    control: { type: "yesNo", yes: "On", no: "Off" },
  },
];

const byKey = new Map(settingCatalog.map((d) => [d.key, d]));

/** The console's definition of `key`, or undefined for a key this console does not know. */
export function settingDefinition(key: string): SettingDefinition | undefined {
  return byKey.get(key);
}

const serverTypes: readonly string[] = ["String", "Int", "Bool", "TimeOfDay", "Enum", "Email", "PostalAddress"];
const scopes: readonly string[] = ["Tenant", "Rooftop", "Both"];
const tiers: readonly string[] = ["Dealer", "Operator", "System"];

/**
 * A definition for a key the server sent that this console does not know: shown under "Other" with its raw key, edited with a
 * plain control for its type (no limits beyond the server's own), or read-only when the type is not known either.
 */
export function genericDefinition(view: { key: string; type: string; scope: string; editableBy: string; enumValues: string[] | null }): SettingDefinition {
  const control = ((): SettingControl => {
    switch (view.type) {
      case "Bool":
        return { type: "yesNo", yes: "Yes", no: "No" };
      case "Int":
        return { type: "number", min: -2147483648, max: 2147483647, unit: "" };
      case "TimeOfDay":
        return { type: "time", earliest: "00:00", latest: "23:59", role: "any" };
      case "Enum":
        return view.enumValues !== null && view.enumValues.length > 0
          ? { type: "choice", options: view.enumValues.map((v) => ({ value: v, label: v })) }
          : { type: "readOnly", note: "This console cannot change this setting." };
      case "String":
      case "Email":
        return { type: "text", maxLength: maxValueLength, multiline: false };
      case "PostalAddress":
        return { type: "text", maxLength: maxValueLength, multiline: true };
      default:
        return { type: "readOnly", note: "This console cannot change this kind of setting." };
    }
  })();
  return {
    key: view.key,
    area: "business",
    name: view.key,
    description: "Not known to this console. Ask engineering what it does.",
    serverType: (serverTypes.includes(view.type) ? view.type : "String") as ServerType,
    scope: (scopes.includes(view.scope) ? view.scope : "Both") as SettingScope,
    tier: (tiers.includes(view.editableBy) ? view.editableBy : "System") as SettingTier,
    defaultValue: null,
    unsetWords: "Not set",
    control,
  };
}
