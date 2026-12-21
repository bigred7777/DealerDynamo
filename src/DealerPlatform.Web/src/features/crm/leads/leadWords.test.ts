import { describe, expect, it } from "vitest";
import { responseAfter, vehicleOf } from "./leadFormat";
import { leadWords } from "./leadWords";

describe("leadWords", () => {
  const all: string[] = [];
  const collect = (value: unknown) => {
    if (typeof value === "string") all.push(value);
    else if (typeof value === "function") collect((value as (...rest: unknown[]) => unknown)(2, 5));
    else if (typeof value === "object" && value !== null) Object.values(value).forEach(collect);
  };
  collect(leadWords);

  it("has words to check", () => {
    expect(all.length).toBeGreaterThan(100);
  });

  it("never says rooftop and has no em or en dashes", () => {
    expect(all.filter((text) => /rooftop|\u2014|\u2013/i.test(text))).toEqual([]);
  });

  it.each([
    ["2026-12-18T13:00:00Z", "2026-12-18T13:00:30Z", "after less than a minute"],
    ["2026-12-18T13:00:00Z", "2026-12-18T12:58:00Z", "after less than a minute"],
    ["2026-12-18T13:00:00Z", "2026-12-18T13:01:00Z", "after 1 minute"],
    ["2026-12-18T13:00:00Z", "2026-12-18T13:12:00Z", "after 12 minutes"],
    ["2026-12-18T13:00:00Z", "2026-12-18T14:00:00Z", "after 1 hour"],
    ["2026-12-18T13:00:00Z", "2026-12-18T15:05:00Z", "after 2 hours 5 minutes"],
    ["2026-12-18T13:00:00Z", "2026-12-20T13:00:00Z", "after 2 days"],
  ])("A response from %s at %s reads %s", (from, at, said) => {
    expect(responseAfter(from, at)).toBe(said);
  });

  it("The_vehicle_reads_its_parts_in_order_and_skips_the_missing_ones", () => {
    expect(vehicleOf({ desiredYear: 2025, desiredMake: "Example", desiredModel: "Hybrid" })).toBe("2025 Example Hybrid");
    expect(vehicleOf({ desiredYear: null, desiredMake: " ", desiredModel: "Hybrid" })).toBe("Hybrid");
    expect(vehicleOf({ desiredYear: null, desiredMake: null, desiredModel: null })).toBe("");
  });
});
