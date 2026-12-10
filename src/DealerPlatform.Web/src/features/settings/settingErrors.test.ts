import { describe, expect, it } from "vitest";
import { ApiError, NetworkError } from "../../api/problem";
import { clearFallback, describeSettingFailure, valueFallback, valueMessageWords } from "./settingErrors";

describe("settingErrors", () => {
  it("maps the server's value sentences to plain words, never quoting raw keys", () => {
    expect(valueMessageWords("The start must be before the effective QuietHoursEnd (18:00); change the end first.")).toBe(
      "The start must be before the end time in use here (6:00 PM). Change the end first.",
    );
    expect(
      valueMessageWords("Quiet hours may only narrow the 08:00-21:00 window: the start must be from 08:00 and before 21:00."),
    ).toBe("Sending can only start from 8:00 AM and before 9:00 PM.");
    expect(
      valueMessageWords(
        "Rooftop Example North Store overrides only QuietHoursEnd; this tenant QuietHoursStart would leave its quiet-hours window empty or outside 08:00-21:00. Change that rooftop's QuietHoursEnd first.",
      ),
    ).toBe(
      "This would leave sending hours empty or outside 8:00 AM to 9:00 PM at Example North Store, which has its own end time. Change that store's value first.",
    );
    expect(valueMessageWords("Must be between 1 and 720.")).toBe("Enter a whole number from 1 to 720.");
    expect(valueMessageWords("Something new the server says.")).toBe(valueFallback);
  });

  it("words a clear's refusal from the store's side", () => {
    expect(valueMessageWords("The end must be after the effective QuietHoursStart (10:00); change the start first.", "clear")).toBe(
      "The group's end time would come before this store's start time (10:00 AM). Change the store's start first.",
    );
    expect(valueMessageWords("The start must be before the effective QuietHoursEnd (09:00); change the end first.", "clear")).toBe(
      "The group's start time would not come before this store's end time (9:00 AM). Change the store's end first.",
    );
  });

  it("treats 412 and 428 alike, and a 404 on clear as already removed", () => {
    for (const status of [412, 428]) expect(describeSettingFailure(new ApiError(status, "x"), "change")?.reload).toBe(true);
    expect(describeSettingFailure(new ApiError(404, "x"), "clear")).toMatchObject({ gone: true, reload: false });
    expect(describeSettingFailure(new ApiError(404, "x"), "change")).toMatchObject({ gone: false, reload: true });
    expect(describeSettingFailure(new NetworkError(new Error("x")), "change")?.unconfirmed).toBe(true);
    expect(describeSettingFailure(new ApiError(401, "x"), "change")).toBeUndefined();
  });

  it("puts a value refusal on the field for a change and in the banner for a clear", () => {
    const refusal = new ApiError(400, "x", { fieldErrors: { value: ["Must be between 1 and 720."] } });
    expect(describeSettingFailure(refusal, "change")?.fields.value).toBe("Enter a whole number from 1 to 720.");
    expect(describeSettingFailure(refusal, "clear")?.lines).toContain(clearFallback);
  });
});
