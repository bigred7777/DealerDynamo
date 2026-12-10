import { describe, expect, it } from "vitest";
import { settingDefinition } from "./settingCatalog";
import { formatTimeOfDay as formatTime } from "../../app/dates";
import { buildSettingRows, changeSentence, clearSentence, consentLimitState, formatValue, sourceWords, type SettingView } from "./settingRows";

const view = (overrides: Partial<SettingView> & { key: string }): SettingView => ({
  value: null,
  source: "default",
  editable: true,
  type: "String",
  scope: "Both",
  editableBy: "Dealer",
  enumValues: null,
  rowVersion: null,
  ...overrides,
});
const stores = [{ id: "store-1", name: "Example North Store" }];
const definition = (key: string) => {
  const d = settingDefinition(key);
  if (d === undefined) throw new Error(key);
  return d;
};

describe("settingRows", () => {
  it("formats times, numbers, choices, switches and unset values in words", () => {
    expect(formatTime("08:00")).toBe("8:00 AM");
    expect(formatTime("12:30")).toBe("12:30 PM");
    expect(formatTime("00:05")).toBe("12:05 AM");
    expect(formatTime("21:00")).toBe("9:00 PM");
    expect(formatValue(definition("LeadResponseSlaMinutes"), "1")).toBe("1 minute");
    expect(formatValue(definition("AppointmentReminderHours"), "720")).toBe("720 hours");
    expect(formatValue(definition("sms.campaignRatePerMinute"), null)).toBe("Not set (as fast as the texting account allows)");
    expect(formatValue(definition("CampaignAudienceScope"), "Group")).toBe("The whole group's customers");
    expect(formatValue(definition("sms.enabled"), "false")).toBe("Off");
    expect(formatValue(definition("TimeZone"), "Pacific Standard Time")).toBe("Pacific Time (Los Angeles, Vancouver)");
    expect(formatValue(definition("TimeZone"), "Some Other Zone")).toBe("Some Other Zone");
    expect(formatValue(definition("AppointmentReminderTemplateId"), "00000000-0000-4000-8000-000000000123")).toBe("Chosen");
    expect(formatValue(definition("AppointmentReminderTemplateId"), null)).toBe("Not chosen");
  });

  it("names where a value comes from", () => {
    expect(sourceWords("default", undefined)).toBe("Default");
    expect(sourceWords("group", "Example North Store")).toBe("Group");
    expect(sourceWords("store", "Example North Store")).toBe("Example North Store");
    expect(sourceWords("clamped", undefined)).toBe("Off because it is not in the contract");
  });

  it("offers Change, Clear or a note depending on the level, scope, tier and source", () => {
    const views = [
      view({ key: "sms.senderName", value: "Own", source: "rooftop", rowVersion: "AAA=" }),
      view({ key: "QuietHoursStart", value: "09:00", source: "tenant", type: "TimeOfDay" }),
      view({ key: "CampaignAudienceScope", source: "default", scope: "Tenant", editableBy: "Operator", editable: false }),
      view({ key: "email.enabled", value: "false", source: "entitlement-clamped", type: "Bool", scope: "Rooftop" }),
      view({ key: "AppointmentReminderTemplateId" }),
    ];
    const atStore = buildSettingRows(views, "store-1", false);
    expect(atStore.map((r) => r.action)).toEqual([
      { kind: "change", canClear: true },
      { kind: "change", canClear: false },
      { kind: "note", text: "Set for the whole group." },
      { kind: "note", text: "Not in the contract.", limitsLink: true },
      { kind: "note", text: "Chosen in the dealer's own area." },
    ]);
    const atGroup = buildSettingRows([view({ key: "email.enabled", scope: "Rooftop", type: "Bool" })], null, false);
    expect(atGroup[0]?.action).toEqual({ kind: "note", text: "Set for each store: choose a store above." });
    expect(buildSettingRows(views, "store-1", true).every((r) => r.action.kind === "none")).toBe(true);
    // The server's tier wins: a System setting is read-only.
    const system = buildSettingRows([view({ key: "sms.senderName", editableBy: "System", editable: false })], null, false);
    expect(system[0]?.definition.tier).toBe("System");
    expect(system[0]?.action).toEqual({ kind: "note", text: "Set by the platform. It cannot be changed here." });
  });

  it("puts unknown keys under Other with a generic control", () => {
    const rows = buildSettingRows([view({ key: "x.new", type: "Int", value: "3", source: "tenant" })], null, false);
    expect(rows[0]).toMatchObject({ area: "other", known: false, action: { kind: "change", canClear: false } });
    expect(rows[0]?.definition.control.type).toBe("number");
  });

  it("says exactly what a change and a clear will do", () => {
    const [inherited] = buildSettingRows([view({ key: "QuietHoursStart", value: "09:00", source: "tenant", type: "TimeOfDay" })], "store-1", false);
    if (inherited === undefined) throw new Error("row");
    expect(changeSentence(inherited, "store-1", stores, "10:00", "Eastern Time")).toBe(
      "Sending starts for Example North Store changes from 9:00 AM (the group value) to 10:00 AM (Eastern Time), as the store's own value.",
    );
    // The same value: inherited becomes the store's own (said so), or already the level's own (nothing to save).
    expect(changeSentence(inherited, "store-1", stores, "09:00", "Eastern Time")).toBe(
      "Sending starts for Example North Store stays 9:00 AM (Eastern Time), but as the store's own value: it will no longer follow the group value.",
    );
    expect(changeSentence(inherited, "store-1", stores, undefined)).toBeUndefined();
    const [group] = buildSettingRows([view({ key: "QuietHoursStart", value: "08:00", source: "default", type: "TimeOfDay" })], null, false);
    if (group === undefined) throw new Error("row");
    expect(changeSentence(group, null, stores, "09:00")).toBe(
      "Sending starts for the whole group changes from 8:00 AM (the default) to 9:00 AM in each store's own time zone. Stores with their own value keep it.",
    );
    const [own] = buildSettingRows([view({ key: "sms.senderName", value: "North", source: "rooftop", rowVersion: "AAA=" })], "store-1", false);
    if (own === undefined) throw new Error("row");
    expect(clearSentence(own, "Example North Store", view({ key: "sms.senderName", value: "Group Name", source: "tenant" }))).toBe(
      "Example North Store's own value (North) is removed. The store then follows the group value: Group Name.",
    );
    expect(clearSentence(own, "Example North Store", view({ key: "sms.senderName", value: null, source: "default" }))).toBe(
      "Example North Store's own value (North) is removed. The store then follows the default: Not set.",
    );
    expect(changeSentence(own, "store-1", stores, "North")).toBe("This is already the value.");
    // An on/off setting that changes for the store says so.
    const [off] = buildSettingRows([view({ key: "sms.enabled", value: "false", source: "rooftop", type: "Bool", scope: "Rooftop", rowVersion: "AAA=" })], "store-1", false);
    if (off === undefined) throw new Error("row");
    expect(clearSentence(off, "Example North Store", view({ key: "sms.enabled", value: "true", source: "default" }))).toBe(
      "Example North Store's own value (Off) is removed. Texting will be turned on for Example North Store, because the default is On.",
    );
    // A multi-line address keeps its lines in the sentence (the summary shows them with pre-line).
    const [address] = buildSettingRows([view({ key: "PostalAddress", value: "1 Old Road", source: "tenant", type: "PostalAddress" })], null, false);
    if (address === undefined) throw new Error("row");
    expect(changeSentence(address, null, stores, "1 Example Street\nSpringfield")).toContain("to 1 Example Street\nSpringfield.");
  });

  it("tells whether the third-party consent override is in force", () => {
    const period = (rooftopId: string | null, value: string, state = "current") => ({
      id: "x",
      key: "sms.allowThirdPartyLeadConsent",
      rooftopId,
      value,
      effectiveFrom: "2026-11-01T00:00:00Z",
      effectiveTo: null,
      contractRef: "C",
      reason: "R",
      state,
      rowVersion: "AAA=",
    });
    expect(consentLimitState([])).toBe("off");
    expect(consentLimitState([period(null, "true")])).toBe("group");
    expect(consentLimitState([period(null, "true", "future")])).toBe("off");
    expect(consentLimitState([period(null, "false"), period("store-1", "true")])).toBe("someStores");
  });
});
