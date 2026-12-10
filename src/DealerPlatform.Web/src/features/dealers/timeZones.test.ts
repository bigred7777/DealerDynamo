import { describe, expect, it } from "vitest";
import { verifiedSqlServerTimeZones } from "../../test/fixtures/sqlServerTimeZones";
import { defaultTimeZone, ianaToWindows, timeZoneOptions } from "./timeZones";

describe("time zones for a new dealer", () => {
  it("offers only Windows ids verified against the server's SQL Server", () => {
    for (const option of timeZoneOptions) {
      expect(verifiedSqlServerTimeZones, option.label).toContain(option.windowsId);
    }
    expect(new Set(timeZoneOptions.map((o) => o.windowsId)).size).toBe(timeZoneOptions.length);
    expect(new Set(timeZoneOptions.map((o) => o.label)).size).toBe(timeZoneOptions.length);
  });

  it("includes the zones without daylight saving, Alaska, Hawaii, Atlantic, Newfoundland and the territories", () => {
    const ids = timeZoneOptions.map((o) => o.windowsId);
    for (const id of [
      "US Mountain Standard Time",
      "Canada Central Standard Time",
      "Alaskan Standard Time",
      "Hawaiian Standard Time",
      "Atlantic Standard Time",
      "Newfoundland Standard Time",
      "Yukon Standard Time",
    ]) {
      expect(ids).toContain(id);
    }
  });

  it("names the places on Atlantic time without daylight saving, the US Virgin Islands included", () => {
    expect(timeZoneOptions.find((o) => o.windowsId === "SA Western Standard Time")?.label).toBe(
      "Atlantic Time without daylight saving (Puerto Rico, US Virgin Islands, Blanc-Sablon)",
    );
    expect(defaultTimeZone("America/St_Thomas")).toBe("SA Western Standard Time");
  });

  it("maps every browser zone it knows to an offered zone", () => {
    const offered = new Set(timeZoneOptions.map((o) => o.windowsId));
    for (const [iana, windows] of Object.entries(ianaToWindows)) {
      expect(offered.has(windows), iana).toBe(true);
    }
  });

  it("picks the default from the browser's zone, or none", () => {
    expect(defaultTimeZone("America/New_York")).toBe("Eastern Standard Time");
    expect(defaultTimeZone("America/Toronto")).toBe("Eastern Standard Time");
    expect(defaultTimeZone("America/Regina")).toBe("Canada Central Standard Time");
    expect(defaultTimeZone("America/Phoenix")).toBe("US Mountain Standard Time");
    expect(defaultTimeZone("America/Whitehorse")).toBe("Yukon Standard Time");
    expect(defaultTimeZone("America/Iqaluit")).toBe("Eastern Standard Time");
    expect(defaultTimeZone("Pacific/Honolulu")).toBe("Hawaiian Standard Time");
    expect(defaultTimeZone("America/Puerto_Rico")).toBe("SA Western Standard Time");
    expect(defaultTimeZone("America/St_Thomas")).toBe("SA Western Standard Time");
    expect(defaultTimeZone("America/Blanc-Sablon")).toBe("SA Western Standard Time");
    expect(defaultTimeZone("America/Atikokan")).toBe("SA Pacific Standard Time");
    expect(defaultTimeZone("Europe/Paris")).toBeUndefined();
    expect(defaultTimeZone("toString")).toBeUndefined();
    expect(defaultTimeZone(undefined)).toBeUndefined();
  });
});
