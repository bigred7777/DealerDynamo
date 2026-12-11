import { z } from "zod";
import { maxReasonLength } from "../../ui/CharacterCount/maxReasonLength";
import type { SettingControl } from "./settingCatalog";
import { settingValueSchema } from "../shared/settingValues";

// The value rules are shared with the dealer area (`features/shared/settingValues`); re-exported for the staff console's imports.
export { minutesOf, normalizeValue, timeBoundsMessage, valueProblem, wholeNumber } from "../shared/settingValues";

export const reasonMessage = `Enter a reason, up to ${String(maxReasonLength)} characters.`;

export const reasonSchema = z.string().trim().min(1, { error: reasonMessage }).max(maxReasonLength, { error: reasonMessage });

/** The change panel's form: the new value (checked against the setting's own rules) and a reason (1 to 500 characters, trimmed). */
export function settingChangeSchema(control: SettingControl) {
  return settingValueSchema(control).extend({ reason: reasonSchema });
}

export type SettingChangeValues = z.input<ReturnType<typeof settingChangeSchema>>;

export const reasonOnlySchema = z.object({ reason: reasonSchema });
export type ReasonOnlyValues = z.input<typeof reasonOnlySchema>;
