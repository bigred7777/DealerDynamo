import { z } from "zod";
import { maxReasonLength } from "../../ui/CharacterCount/maxReasonLength";
import type { SettingControl } from "./settingCatalog";
import { formatTimeOfDay } from "../../app/dates";

export const reasonMessage = `Enter a reason, up to ${String(maxReasonLength)} characters.`;

export const reasonSchema = z.string().trim().min(1, { error: reasonMessage }).max(maxReasonLength, { error: reasonMessage });

const numberFormat = new Intl.NumberFormat("en-US");

/** "HH:mm" (or "H:mm") as minutes since midnight, or undefined. */
export function minutesOf(value: string): number | undefined {
  const match = /^(\d{1,2}):(\d{2})$/.exec(value.trim());
  if (match === null) return undefined;
  const hours = Number(match[1]);
  const minutes = Number(match[2]);
  if (hours > 23 || minutes > 59) return undefined;
  return hours * 60 + minutes;
}

/** A whole number as typed ("15", " 720 "), or undefined ("1.5", "1,000", "abc", ""). */
export function wholeNumber(typed: string): number | undefined {
  const trimmed = typed.trim();
  if (!/^-?\d+$/.test(trimmed)) return undefined;
  const n = Number(trimmed);
  return Number.isSafeInteger(n) ? n : undefined;
}

// Control characters other than line breaks, which the server refuses in every value (line breaks only in a postal address).
// eslint-disable-next-line no-control-regex
const controlCharacters = /[\u0000-\u0009\u000b\u000c\u000e-\u001f\u007f-\u009f]/;
const lineBreaks = /[\r\n]/;

/** The message for a value outside a time control's bounds, mirroring the server's rule for that end of the sending window. */
export function timeBoundsMessage(control: Extract<SettingControl, { type: "time" }>): string {
  if (control.role === "start") return `Choose a time from ${formatTimeOfDay(control.earliest)} and before ${formatTimeOfDay(control.latest)}.`;
  if (control.role === "end") return `Choose a time after ${formatTimeOfDay(control.earliest)} and no later than ${formatTimeOfDay(control.latest)}.`;
  return "Choose a time of day.";
}

/**
 * The value as the server will store it, when `typed` is acceptable for `control` (mirroring SettingsCatalog: trimmed; a whole number
 * within the range; "HH:mm" within the sending window's bounds; one of the choices; text of 1 to its length, no control characters),
 * else undefined.
 */
export function normalizeValue(control: SettingControl, typed: string): string | undefined {
  return valueProblem(control, typed) === undefined ? normalized(control, typed) : undefined;
}

function normalized(control: SettingControl, typed: string): string {
  const trimmed = typed.trim();
  if (control.type === "number") return String(wholeNumber(trimmed));
  if (control.type === "time") {
    const minutes = minutesOf(trimmed) ?? 0;
    return `${String(Math.floor(minutes / 60)).padStart(2, "0")}:${String(minutes % 60).padStart(2, "0")}`;
  }
  return trimmed;
}

/** Why `typed` is not acceptable for `control`, in plain words, or undefined when it is. */
export function valueProblem(control: SettingControl, typed: string): string | undefined {
  const trimmed = typed.trim();
  switch (control.type) {
    case "yesNo":
      return trimmed === "true" || trimmed === "false" ? undefined : "Choose a value.";
    case "choice":
      return control.options.some((o) => o.value === trimmed) ? undefined : "Choose one of the options.";
    case "timeZone":
      return trimmed === "" ? "Choose a time zone." : undefined;
    case "number": {
      const n = wholeNumber(trimmed);
      const range = `${numberFormat.format(control.min)} to ${numberFormat.format(control.max)}`;
      if (n === undefined) return `Enter a whole number from ${range}, with no decimals or commas.`;
      return n < control.min || n > control.max ? `Enter a whole number from ${range}.` : undefined;
    }
    case "time": {
      const minutes = minutesOf(trimmed);
      if (minutes === undefined) return "Enter a time of day.";
      const earliest = minutesOf(control.earliest) ?? 0;
      const latest = minutesOf(control.latest) ?? 24 * 60;
      const inside =
        control.role === "start"
          ? minutes >= earliest && minutes < latest
          : control.role === "end"
            ? minutes > earliest && minutes <= latest
            : true;
      return inside ? undefined : timeBoundsMessage(control);
    }
    case "text": {
      const length = `up to ${numberFormat.format(control.maxLength)} characters`;
      if (trimmed.length === 0) return `Enter a value, ${length}.`;
      if (trimmed.length > control.maxLength) return `Use at most ${numberFormat.format(control.maxLength)} characters.`;
      if (controlCharacters.test(trimmed) || (!control.multiline && lineBreaks.test(trimmed))) {
        return control.multiline ? "Remove special characters such as tabs." : "Keep it on one line, without special characters such as tabs.";
      }
      return undefined;
    }
    default:
      return "This setting cannot be changed here.";
  }
}

/** The change panel's form: the new value (checked against the setting's own rules) and a reason (1 to 500 characters, trimmed). */
export function settingChangeSchema(control: SettingControl) {
  return z.object({
    value: z.string().superRefine((value, context) => {
      const problem = valueProblem(control, value);
      if (problem !== undefined) context.addIssue({ code: "custom", message: problem });
    }),
    reason: reasonSchema,
  });
}

export type SettingChangeValues = z.input<ReturnType<typeof settingChangeSchema>>;

export const reasonOnlySchema = z.object({ reason: reasonSchema });
export type ReasonOnlyValues = z.input<typeof reasonOnlySchema>;
