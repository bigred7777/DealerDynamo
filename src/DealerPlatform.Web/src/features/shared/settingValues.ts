import { z } from "zod";
import { formatTimeOfDay } from "../../app/dates";
import type { SettingControl } from "../settings/settingCatalog";
import { timeZoneLabel } from "./timeZones";

/**
 * The value rules of a setting, shared by the staff console's change panel (`features/settings/settingForm.ts` re-exports them) and the
 * dealer area's. They mirror the server's type checks and the bounds in `settingCatalog` (`SettingsCatalog`: trimmed; a whole number
 * within the range; "HH:mm" within the sending window's bounds; one of the choices; text of 1 to its length, no control characters).
 * Pure: no request, no clock.
 */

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

/** The value as the server will store it, when `typed` is acceptable for `control`, else undefined. */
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

/** The new value of a setting, checked against the setting's own rules (`valueProblem`). */
export function settingValueSchema(control: SettingControl) {
  return z.object({
    value: z.string().superRefine((value, context) => {
      const problem = valueProblem(control, value);
      if (problem !== undefined) context.addIssue({ code: "custom", message: problem });
    }),
  });
}

export type SettingValueValues = z.input<ReturnType<typeof settingValueSchema>>;

/** The help lines a control's own limits give: the number range, the text length, or the time bounds. */
export function controlHelp(control: SettingControl): string[] {
  const lines: (string | undefined)[] = [
    control.type === "number"
      ? `A whole number from ${control.min.toLocaleString("en-US")} to ${control.max.toLocaleString("en-US")}${control.unit === "" ? "" : ` (${control.unit})`}.`
      : undefined,
    control.type === "text" ? `Up to ${control.maxLength.toLocaleString("en-US")} characters.` : undefined,
    control.type === "time" && control.role !== "any" ? timeBoundsMessage(control).replace(/^Choose a time /, "A time ") : undefined,
  ];
  return lines.filter((line) => line !== undefined);
}

/**
 * Which time zone a time of day is read in: at the group level each store's own (`zone` is then the group's, if known); at a store,
 * that store's (`zone` its Windows id, or null/undefined/"" when not set).
 */
export function zoneHelp(level: "group" | "store", zone: string | null | undefined): string {
  if (level === "group") return `Each store applies it in its own time zone.${zone === null || zone === undefined || zone === "" ? "" : ` The group's time zone is ${timeZoneLabel(zone)}.`}`;
  return zone === undefined || zone === null || zone === "" ? "In the store's time zone, which is not set." : `In the store's time zone: ${timeZoneLabel(zone)}.`;
}
