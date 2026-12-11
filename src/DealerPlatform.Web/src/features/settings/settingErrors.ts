import { reasonCodeOf } from "../../api/problem";
import { describeReason } from "../../api/reasonCodes";
import { describeSettingFailureWith, type SettingFailureWords, type SettingProblem } from "../shared/settingFailure";
import { reasonMessage } from "./settingForm";

// The value sentences and the failure logic are shared with the dealer area (`features/shared/settingFailure`); re-exported here.
export { clearFallback, valueFallback, valueMessageWords, type SettingProblem } from "../shared/settingFailure";

/** The staff console's words for a failed settings write (`opsPutSetting`, `opsClearSetting`). */
const staffWords: SettingFailureWords = {
  unexpected: ["Something went wrong. Nothing was sent.", "Reload the page and try again, and report it to engineering if it happens again."],
  unconfirmed: ["We could not confirm whether the change was saved.", "What you typed is still here. Check the setting before you try again."],
  stale: ["Someone else changed this setting while you were working. Nothing was saved.", "Reload to see the latest value, then try again. What you typed is still here."],
  forbidden: () => ["Nothing was saved.", "You do not have access to change this dealer's settings. If you think you should, ask whoever manages staff accounts."],
  notFound: ["Nothing was saved.", "This dealer or store no longer exists. Reload to see the latest values."],
  gone: "This store's own value was already removed, so the store follows the group value.",
  wrongLevel: "This setting cannot be set at this level. Reload to see the latest values.",
  unknownField: "The server did not accept the change. Report it to engineering.",
  fixFields: "Correct the fields marked with a problem, then try again.",
  reasonField: reasonMessage,
  other: (error) => {
    const code = reasonCodeOf(error);
    if (code === undefined) return ["Nothing was saved.", error.message];
    const reason = describeReason(code);
    return ["Nothing was saved.", reason.title, reason.remedy, `Code for support: ${code}`];
  },
};

/**
 * What to say for a failed change (`opsPutSetting`) or clear (`opsClearSetting`). Undefined for a 401 (the sign-in layer's). The
 * server's own sentences are shown only through `valueMessageWords`.
 */
export function describeSettingFailure(error: unknown, operation: "change" | "clear"): SettingProblem | undefined {
  return describeSettingFailureWith(error, operation, staffWords);
}
