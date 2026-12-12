import { reasonCodeOf, type ApiError } from "../../../api/problem";
import { describeSettingFailureWith, type SettingFailureWords, type SettingProblem } from "../../shared/settingFailure";

/**
 * The 403 titles `PUT /api/settings/{key}` answers with that the dealer's page explains, exactly as `SettingsEndpoints.cs` writes them
 * (`config/dealerSettingRefusals.test.ts` reads the server's file and fails when one is no longer there). `ApiError.message` carries a
 * 403's title.
 */
export const settingRefusalWords: Readonly<Record<string, string>> = {
  "This setting cannot be changed at your level.": "DealerDynamo sets this setting, so it cannot be changed here.",
  "Tenant-wide settings need crm.configure at every rooftop.":
    "Changing this for your whole group needs the right to change settings at every store. You can change it for a single store, or ask the person who manages your DealerDynamo account.",
};

const support = "If it happens again, contact DealerDynamo support.";

/** The dealer's words for a failed change or clear (the refusal logic is the staff console's, shared). */
export const dealerSettingWords: SettingFailureWords = {
  unexpected: ["Something went wrong. Nothing was sent.", `Reload the page and try again. ${support}`],
  unconfirmed: ["We could not confirm whether the change was saved.", "What you typed is still here. Check the setting before you try again."],
  stale: ["Someone else changed this setting while you were working. Nothing was saved.", "Reload to see the latest value, then try again. What you typed is still here."],
  forbidden: (error: ApiError) => [
    "Nothing was saved.",
    settingRefusalWords[error.message] ?? "You do not have access to change this right now. If you think you should, ask the person who manages your DealerDynamo account.",
  ],
  notFound: ["Nothing was saved.", "This store is no longer available to you. Reload to see the latest values."],
  gone: "This store's own value was already removed, so the store already follows your group's value or the default.",
  wrongLevel: "This setting cannot be set at this level. Reload to see the latest values.",
  unknownField: `We could not save this change. ${support}`,
  fixFields: "Correct the value, then try again.",
  // The dealer's panels have no reason field (the server takes none).
  reasonField: "",
  other: (error: ApiError) => {
    const code = reasonCodeOf(error);
    return ["Nothing was saved.", `We could not save this change. ${support}`, ...(code === undefined ? [] : [`Code for support: ${code}`])];
  },
};

/** A clear's panel has nothing typed in it, so its 412 or 428 does not say what was typed is kept. */
const dealerClearWords: SettingFailureWords = {
  ...dealerSettingWords,
  stale: ["Someone else changed this setting while you were working. Nothing was saved.", "Reload to see the latest value, then try again."],
};

/** What to say for a failed change or clear in the dealer's area. Undefined for a 401 (the sign-in layer's). */
export function describeDealerSettingFailure(error: unknown, operation: "change" | "clear"): SettingProblem | undefined {
  return describeSettingFailureWith(error, operation, operation === "clear" ? dealerClearWords : dealerSettingWords);
}

/** Said in a panel whose request was refused because the session ended (view-as) or the dealer closed. */
export function sessionEndedWords(mode: "dealer" | "viewAs"): string {
  return mode === "viewAs" ? "Viewing as the dealer has ended. Nothing was saved." : "Nothing was saved.";
}

export const viewAsRecordedLine = "Recorded as DealerDynamo staff acting for the dealer, with the reason you gave when you started viewing.";
export const viewAsClearLine =
  "Staff cannot clear a store's own value while viewing as the dealer. Do it in the staff console's Settings tab for this dealer, with a reason.";
