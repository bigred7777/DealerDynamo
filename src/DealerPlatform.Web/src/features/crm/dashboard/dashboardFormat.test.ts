import { describe, expect, it } from "vitest";
import { dashboard, emptyDashboard } from "../../../test/fixtures/crmDashboard";
import { formatCount, formatMinutes, formatPercent, personName, ratesOf } from "./dashboardFormat";

describe("dashboardFormat", () => {
  it("Counts_are_grouped", () => {
    expect(formatCount(0)).toBe("0");
    expect(formatCount(1234)).toBe("1,234");
  });

  it("Percentages_are_as_sent_with_no_trailing_zero", () => {
    expect(formatPercent(86.7)).toBe("86.7%");
    expect(formatPercent(40)).toBe("40%");
    expect(formatPercent(0)).toBe("0%");
    expect(formatPercent(133.3)).toBe("133.3%");
  });

  it("Minutes_are_as_sent_with_hours_from_an_hour_up", () => {
    expect(formatMinutes(0)).toBe("0 minutes");
    expect(formatMinutes(1)).toBe("1 minute");
    expect(formatMinutes(12.5)).toBe("12.5 minutes");
    expect(formatMinutes(59.9)).toBe("59.9 minutes");
    expect(formatMinutes(60)).toBe("60 minutes (about 1 hour)");
    expect(formatMinutes(90)).toBe("90 minutes (about 1.5 hours)");
    expect(formatMinutes(1250.5)).toBe("1,250.5 minutes (about 20.8 hours)");
  });

  it("A_rate_with_nothing_to_divide_is_words_never_0_percent", () => {
    const none = ratesOf(emptyDashboard());
    expect(none.within).toEqual({ kind: "none", text: "No responses yet" });
    expect(none.show).toEqual({ kind: "none", text: "No appointments set" });
    expect(none.close).toEqual({ kind: "none", text: "No leads in these days" });
    const unanswered = ratesOf(emptyDashboard({ leads: 5, firstResponse: { medianMinutes: null, averageMinutes: null, withinSlaPercent: 0, noResponse: 5 } }));
    expect(unanswered.within).toEqual({ kind: "none", text: "No responses yet" });
    expect(unanswered.close).toEqual({ kind: "rate", percent: 0, text: "0%", detail: "0 sold, 5 received" });
  });

  it("Rates_come_from_the_server_with_their_counts", () => {
    const rates = ratesOf(dashboard());
    expect(rates.within).toEqual({ kind: "rate", percent: 86.7, text: "86.7%", detail: "of 30 answered" });
    expect(rates.show).toEqual({ kind: "rate", percent: 64.3, text: "64.3%", detail: "18 of 28 showed" });
    expect(rates.close).toEqual({ kind: "rate", percent: 23.7, text: "23.7%", detail: "9 sold, 38 received" });
  });

  it("A_person_with_no_name_reads_Name_unavailable", () => {
    expect(personName("Morgan Example")).toBe("Morgan Example");
    expect(personName("")).toBe("Name unavailable");
    expect(personName("  ")).toBe("Name unavailable");
    expect(personName("Name unavailable")).toBe("Name unavailable");
  });
});
