import { describe, expect, it } from "vitest";
import { accountModeText, channelName, liveText, overviewStatus } from "./overviewWords";

const today = new Date(2026, 11, 10, 9, 30);

describe("overviewWords", () => {
  it("words each status in the dealer's voice over the shared account state", () => {
    expect(overviewStatus({ status: "Active", trialEndsAt: null }, today)).toEqual({
      text: "Active",
      tone: "good",
      sentence: "Your account is active.",
    });
    expect(overviewStatus({ status: "Suspended", trialEndsAt: null }, today)).toMatchObject({ text: "Suspended", tone: "warn" });
    expect(overviewStatus({ status: "Closed", trialEndsAt: null }, today)).toMatchObject({ sentence: "Your account is closed." });
    expect(overviewStatus({ status: "Trial", trialEndsAt: null }, today)).toMatchObject({ text: "Trial", sentence: "You are on a trial." });
    expect(overviewStatus({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }, today)).toEqual({
      text: "Trial until 31 Dec 2026",
      tone: "info",
      sentence: "Your trial runs until 31 Dec 2026.",
    });
    expect(overviewStatus({ status: "Trial", trialEndsAt: "2026-12-03T23:59:59Z" }, today)).toEqual({
      text: "Trial ended 3 Dec 2026",
      tone: "warn",
      sentence: "Your trial ended on 3 Dec 2026.",
    });
  });

  it("words channels, account modes and live states", () => {
    expect(channelName("Sms")).toBe("Texting");
    expect(channelName("Email")).toBe("Email");
    expect(accountModeText("Managed")).toBe("Managed by DealerDynamo");
    expect(accountModeText("DealerOwned")).toBe("Your own account");
    expect(liveText(true, 3)).toBe("Live");
    expect(liveText(false, 1)).toBe("Not live yet");
    expect(liveText(false, 2)).toBe("Not live at every store yet");
    expect(liveText(false, 0)).toBe("No stores yet");
    expect(liveText(true, 0)).toBe("No stores yet");
  });
});
