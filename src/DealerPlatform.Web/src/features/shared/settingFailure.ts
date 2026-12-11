import { ApiError, NetworkError } from "../../api/problem";
import { formatTimeOfDay } from "../../app/dates";
import { settingDefinition } from "../settings/settingCatalog";

/**
 * How a failed setting change or clear is described, shared by the staff console (`features/settings/settingErrors.ts`, with staff
 * words) and the dealer area (with the dealer's words). The server's `errors.value` sentences quote raw keys and HH:mm times, so they
 * are only ever shown through `valueMessageWords`. Pure: no request.
 */

/** A refusal or failure of a settings write, in plain words, for a Banner inside the panel. */
export interface SettingProblem {
  lines: string[];
  /** Offer Reload: someone else changed or created the value (412, 428); no new version comes back, so the list is read again. */
  reload: boolean;
  /** No answer or a 5xx: nothing was confirmed. */
  unconfirmed: boolean;
  /** A clear found no store value left: someone else already removed it (404). */
  gone: boolean;
  /** Field errors the panel can put on its own fields. */
  fields: Partial<Record<"value" | "reason", string>>;
}

/** The end of the sending window a quiet-hours key names: "start" or "end". */
const windowEnd = (key: string) => (key === "QuietHoursStart" ? "start" : key === "QuietHoursEnd" ? "end" : (settingDefinition(key)?.name.toLowerCase() ?? "other"));

/**
 * Plain words for the `errors.value` sentences a setting write answers with (SettingsCatalog's type checks and validators,
 * SettingsService's quiet-hours checks). A sentence not listed here gets the fallback.
 */
const knownValueMessages: readonly { pattern: RegExp; words: (m: RegExpExecArray) => string }[] = [
  {
    pattern: /^Quiet hours may only narrow the (\d\d:\d\d)-(\d\d:\d\d) window: the start must be/,
    words: (m) => `Sending can only start from ${formatTimeOfDay(m[1] ?? "")} and before ${formatTimeOfDay(m[2] ?? "")}.`,
  },
  {
    pattern: /^Quiet hours may only narrow the (\d\d:\d\d)-(\d\d:\d\d) window: the end must be/,
    words: (m) => `Sending can only end after ${formatTimeOfDay(m[1] ?? "")} and no later than ${formatTimeOfDay(m[2] ?? "")}.`,
  },
  {
    pattern: /^The start must be before the effective (\w+) \((\d\d:\d\d)\)/,
    words: (m) => `The start must be before the ${windowEnd(m[1] ?? "")} time in use here (${formatTimeOfDay(m[2] ?? "")}). Change the ${windowEnd(m[1] ?? "")} first.`,
  },
  {
    pattern: /^The end must be after the effective (\w+) \((\d\d:\d\d)\)/,
    words: (m) => `The end must be after the ${windowEnd(m[1] ?? "")} time in use here (${formatTimeOfDay(m[2] ?? "")}). Change the ${windowEnd(m[1] ?? "")} first.`,
  },
  {
    pattern: /^Rooftop (.+) overrides only (\w+); this tenant (\w+) would leave/,
    words: (m) =>
      `This would leave sending hours empty or outside 8:00 AM to 9:00 PM at ${m[1] ?? "a store"}, which has its own ${windowEnd(m[2] ?? "")} time. Change that store's value first.`,
  },
  {
    pattern: /^The value this store would follow is not valid/,
    words: () => "The group value this store would follow is not valid. Change the group value first.",
  },
  { pattern: /^Must be between (-?\d+) and (-?\d+)\.$/, words: (m) => `Enter a whole number from ${m[1] ?? ""} to ${m[2] ?? ""}.` },
  { pattern: /^At most (\d+) characters\.$/, words: (m) => `Use at most ${m[1] ?? ""} characters.` },
  { pattern: /^A value is required\.$/, words: () => "Enter a value." },
  { pattern: /^Must be a whole number\.$/, words: () => "Enter a whole number." },
  { pattern: /^Must be true or false\.$/, words: () => "Choose a value." },
  { pattern: /^Must be a time of day/, words: () => "Enter a time of day." },
  { pattern: /^Must be one of /, words: () => "Choose one of the options." },
  { pattern: /^Must be a Windows time zone id/, words: () => "Choose a time zone from the list." },
  { pattern: /^Must be an email address\.$/, words: () => "Enter an email address." },
  { pattern: /^Control characters are not allowed\.$/, words: () => "Remove special characters such as tabs." },
];

/**
 * The same sentences when they refuse a clear: they then judge the group value the store would follow against the store's own other
 * value, so they are worded from the store's side.
 */
const knownClearMessages: readonly { pattern: RegExp; words: (m: RegExpExecArray) => string }[] = [
  {
    // Clearing the store's start: the group start would not be before the store's own end.
    pattern: /^The start must be before the effective (\w+) \((\d\d:\d\d)\)/,
    words: (m) => `The group's start time would not come before this store's end time (${formatTimeOfDay(m[2] ?? "")}). Change the store's end first.`,
  },
  {
    // Clearing the store's end: the group end would not be after the store's own start.
    pattern: /^The end must be after the effective (\w+) \((\d\d:\d\d)\)/,
    words: (m) => `The group's end time would come before this store's start time (${formatTimeOfDay(m[2] ?? "")}). Change the store's start first.`,
  },
  {
    pattern: /^The value this store would follow is not valid/,
    words: () => "The group value this store would follow is not valid. Change the group value first.",
  },
];

export const valueFallback = "The server did not accept this value. Check it and try again.";
export const clearFallback = "The store cannot follow the group value as it is. Check the group value and the store's other values, then try again.";

/** The words for one `errors.value` sentence of a change or a clear (or the fallback). */
export function valueMessageWords(message: string | undefined, operation: "change" | "clear" = "change"): string {
  const fallback = operation === "clear" ? clearFallback : valueFallback;
  if (message === undefined) return fallback;
  for (const known of operation === "clear" ? knownClearMessages : knownValueMessages) {
    const match = known.pattern.exec(message);
    if (match !== null) return known.words(match);
  }
  return fallback;
}

/** The words of one console (staff or dealer) for the refusals whose wording depends on who reads it. */
export interface SettingFailureWords {
  /** Not an API answer at all (a programming error): nothing was sent. */
  unexpected: string[];
  /** No answer or a 5xx. */
  unconfirmed: string[];
  /** 412 or 428: changed or created by someone else meanwhile. */
  stale: string[];
  /** A 403 (other than a session end, which the caller handles first). */
  forbidden: (error: ApiError) => string[];
  /** A 404 on a change: the dealer or store is gone. */
  notFound: string[];
  /** A 404 on a clear: the store's own value was already removed. */
  gone: string;
  /** A 400 on `rooftopId`. */
  wrongLevel: string;
  /** A 400 on a field the panel does not know. */
  unknownField: string;
  /** Said after field errors. */
  fixFields: string;
  /** The message for a refused `reason` field (staff only; the dealer's panel has none). */
  reasonField: string;
  /** Anything else (with a reason code or not). */
  other: (error: ApiError) => string[];
}

const base = { reload: false, unconfirmed: false, gone: false, fields: {} };

/** What to say for a failed change or clear, in `words`. Undefined for a 401 (the sign-in layer's). */
export function describeSettingFailureWith(error: unknown, operation: "change" | "clear", words: SettingFailureWords): SettingProblem | undefined {
  if (!(error instanceof ApiError) && !(error instanceof NetworkError)) return { ...base, lines: words.unexpected };
  if (error instanceof NetworkError || error.status >= 500) return { ...base, unconfirmed: true, lines: words.unconfirmed };
  if (error.status === 401) return undefined;
  // 412: changed since it was read. 428: the PUT sent no version because there was no value at this level when it was read, and
  // someone has since created one (or, for a clear, a programming error that a reload also clears).
  if (error.status === 412 || error.status === 428) return { ...base, reload: true, lines: words.stale };
  if (error.status === 403) return { ...base, lines: words.forbidden(error) };
  if (error.status === 404) {
    if (operation === "clear") return { ...base, gone: true, lines: [words.gone] };
    return { ...base, reload: true, lines: words.notFound };
  }
  if (error.status === 400 && error.fieldErrors !== undefined) {
    const fields: SettingProblem["fields"] = {};
    const lines = ["Nothing was saved."];
    for (const [name, messages] of Object.entries(error.fieldErrors)) {
      if (name === "value") {
        const text = valueMessageWords(messages[0], operation);
        // A clear has no value field: its refusal (the value the store would fall back to) goes in the banner.
        if (operation === "change") fields.value = text;
        else lines.push(text);
      } else if (name === "reason") {
        fields.reason = words.reasonField;
      } else if (name === "rooftopId") {
        lines.push(words.wrongLevel);
      } else {
        lines.push(words.unknownField);
      }
    }
    if (Object.keys(fields).length > 0) lines.push(words.fixFields);
    return { ...base, lines, fields };
  }
  return { ...base, lines: words.other(error) };
}
