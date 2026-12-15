/**
 * The time zones a new dealer can be given: the United States and Canada, east to west.
 *
 * The server rule this follows: `platform.usp_CreateTenantV2` (src/DealerPlatform.Data/Sql/Repeatable/119_usp_create_tenant_v2.sql;
 * its predecessor `platform.usp_CreateTenant`, 110_usp_create_tenant.sql, has the same check until Task 7 of people data encryption)
 * accepts a zone only if `sys.time_zone_info` lists it, and SQL Server lists Windows zone ids ("Eastern Standard Time"), not IANA
 * ids ("America/New_York"); the setting is read as a Windows id everywhere (SettingsCatalog, RooftopClock). So each option's value
 * is the Windows id. Every id here was checked against the SQL Server image the server tests pin (see
 * src/test/fixtures/sqlServerTimeZones.ts, which the test compares with).
 */
export interface TimeZoneOption {
  /** The value sent to the server. */
  windowsId: string;
  /** What staff see. */
  label: string;
}

export const timeZoneOptions: readonly TimeZoneOption[] = [
  { windowsId: "Newfoundland Standard Time", label: "Newfoundland Time (St. John's)" },
  { windowsId: "Atlantic Standard Time", label: "Atlantic Time (Halifax)" },
  { windowsId: "SA Western Standard Time", label: "Atlantic Time without daylight saving (Puerto Rico, US Virgin Islands, Blanc-Sablon)" },
  { windowsId: "Eastern Standard Time", label: "Eastern Time (New York, Toronto)" },
  { windowsId: "SA Pacific Standard Time", label: "Eastern Time without daylight saving (Atikokan)" },
  { windowsId: "Central Standard Time", label: "Central Time (Chicago, Winnipeg)" },
  { windowsId: "Canada Central Standard Time", label: "Central Time without daylight saving (Saskatchewan)" },
  { windowsId: "Mountain Standard Time", label: "Mountain Time (Denver, Edmonton)" },
  { windowsId: "US Mountain Standard Time", label: "Mountain Time without daylight saving (Arizona)" },
  { windowsId: "Yukon Standard Time", label: "Yukon Time (Whitehorse)" },
  { windowsId: "Pacific Standard Time", label: "Pacific Time (Los Angeles, Vancouver)" },
  { windowsId: "Alaskan Standard Time", label: "Alaska Time (Anchorage)" },
  { windowsId: "Aleutian Standard Time", label: "Aleutian Time (Adak)" },
  { windowsId: "Hawaiian Standard Time", label: "Hawaii Time (Honolulu)" },
];

const zones = (windowsId: string, ...iana: string[]) => iana.map((id) => [id, windowsId] as const);

/** The browser's IANA zone to the option it selects by default. A zone not listed here (any zone outside the United States and Canada) gives no default. */
export const ianaToWindows: Readonly<Record<string, string>> = Object.fromEntries([
  ...zones("Newfoundland Standard Time", "America/St_Johns"),
  ...zones("Atlantic Standard Time", "America/Halifax", "America/Glace_Bay", "America/Moncton", "America/Goose_Bay"),
  ...zones("SA Western Standard Time", "America/Puerto_Rico", "America/St_Thomas", "America/Blanc-Sablon"),
  ...zones("SA Pacific Standard Time", "America/Atikokan", "America/Coral_Harbour"),
  ...zones(
    "Eastern Standard Time",
    "America/New_York",
    "America/Detroit",
    "America/Toronto",
    "America/Montreal",
    "America/Nipigon",
    "America/Thunder_Bay",
    "America/Iqaluit",
    "America/Pangnirtung",
    "America/Indiana/Indianapolis",
    "America/Indianapolis",
    "America/Indiana/Marengo",
    "America/Indiana/Petersburg",
    "America/Indiana/Vevay",
    "America/Indiana/Vincennes",
    "America/Indiana/Winamac",
    "America/Kentucky/Louisville",
    "America/Louisville",
    "America/Kentucky/Monticello",
  ),
  ...zones(
    "Central Standard Time",
    "America/Chicago",
    "America/Winnipeg",
    "America/Rainy_River",
    "America/Rankin_Inlet",
    "America/Resolute",
    "America/Menominee",
    "America/Indiana/Knox",
    "America/Indiana/Tell_City",
    "America/North_Dakota/Beulah",
    "America/North_Dakota/Center",
    "America/North_Dakota/New_Salem",
  ),
  ...zones("Canada Central Standard Time", "America/Regina", "America/Swift_Current"),
  ...zones(
    "Mountain Standard Time",
    "America/Denver",
    "America/Boise",
    "America/Edmonton",
    "America/Yellowknife",
    "America/Inuvik",
    "America/Cambridge_Bay",
  ),
  ...zones("US Mountain Standard Time", "America/Phoenix", "America/Creston", "America/Dawson_Creek", "America/Fort_Nelson"),
  ...zones("Yukon Standard Time", "America/Whitehorse", "America/Dawson"),
  ...zones("Pacific Standard Time", "America/Los_Angeles", "America/Vancouver"),
  ...zones("Alaskan Standard Time", "America/Anchorage", "America/Juneau", "America/Sitka", "America/Nome", "America/Yakutat", "America/Metlakatla"),
  ...zones("Aleutian Standard Time", "America/Adak"),
  ...zones("Hawaiian Standard Time", "Pacific/Honolulu"),
]);

/** The option a browser in `ianaZone` starts on, or undefined when the zone is not one of ours. */
export function defaultTimeZone(ianaZone: string | undefined): string | undefined {
  if (ianaZone === undefined || !Object.hasOwn(ianaToWindows, ianaZone)) return undefined;
  return ianaToWindows[ianaZone];
}

/** The browser's IANA zone, or undefined if it cannot tell. */
export function browserTimeZone(): string | undefined {
  try {
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    return zone === "" ? undefined : zone;
  } catch {
    return undefined;
  }
}

/** A Windows zone id in words ("Eastern Time (New York, Toronto)"), or the id itself when it is not one of the options. */
export function timeZoneLabel(windowsId: string): string {
  return timeZoneOptions.find((o) => o.windowsId === windowsId)?.label ?? windowsId;
}

/** A Windows zone id as a short name for beside a time ("Eastern Time"): the label without its examples, or the id itself. */
export function timeZoneShortName(windowsId: string): string {
  return timeZoneLabel(windowsId).replace(/ \(.*\)$/, "");
}
