import { describe, expect, it } from "vitest";
import { settingDefinition } from "./settingCatalog";
import { normalizeValue, valueProblem } from "./settingForm";

const control = (key: string) => {
  const d = settingDefinition(key);
  if (d === undefined) throw new Error(key);
  return d.control;
};

describe("settingForm", () => {
  it("checks whole numbers against the setting's range", () => {
    const sla = control("LeadResponseSlaMinutes");
    expect(valueProblem(sla, "0")).toBe("Enter a whole number from 1 to 10,080.");
    expect(valueProblem(sla, "10081")).toBe("Enter a whole number from 1 to 10,080.");
    expect(valueProblem(sla, "1.5")).toBe("Enter a whole number from 1 to 10,080, with no decimals or commas.");
    expect(valueProblem(sla, "1,000")).toBe("Enter a whole number from 1 to 10,080, with no decimals or commas.");
    expect(normalizeValue(sla, " 30 ")).toBe("30");
  });

  it("checks times against the sending window, as the server does", () => {
    expect(valueProblem(control("QuietHoursStart"), "08:00")).toBeUndefined();
    expect(valueProblem(control("QuietHoursStart"), "21:00")).toBe("Choose a time from 8:00 AM and before 9:00 PM.");
    expect(valueProblem(control("QuietHoursStart"), "07:59")).toBe("Choose a time from 8:00 AM and before 9:00 PM.");
    expect(valueProblem(control("QuietHoursEnd"), "21:00")).toBeUndefined();
    expect(valueProblem(control("QuietHoursEnd"), "08:00")).toBe("Choose a time after 8:00 AM and no later than 9:00 PM.");
    expect(valueProblem(control("QuietHoursEnd"), "")).toBe("Enter a time of day.");
    expect(normalizeValue(control("QuietHoursEnd"), "9:05")).toBe("09:05");
  });

  it("checks text length after trimming, and line breaks only in an address", () => {
    expect(valueProblem(control("sms.senderName"), "   ")).toBe("Enter a value, up to 50 characters.");
    expect(valueProblem(control("sms.senderName"), "x".repeat(51))).toBe("Use at most 50 characters.");
    expect(valueProblem(control("sms.senderName"), ` ${"x".repeat(50)} `)).toBeUndefined();
    expect(valueProblem(control("sms.senderName"), "Two\nlines")).toBe("Keep it on one line, without special characters such as tabs.");
    expect(valueProblem(control("PostalAddress"), "1 Example Street\nSpringfield")).toBeUndefined();
    expect(valueProblem(control("PostalAddress"), "Tab\there")).toBe("Remove special characters such as tabs.");
  });

  it("accepts only the listed choices and yes or no", () => {
    expect(valueProblem(control("CampaignAudienceScope"), "Everyone")).toBe("Choose one of the options.");
    expect(valueProblem(control("CampaignAudienceScope"), "Group")).toBeUndefined();
    expect(valueProblem(control("sms.enabled"), "")).toBe("Choose a value.");
    expect(valueProblem(control("sms.enabled"), "true")).toBeUndefined();
  });
});
