// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { maxValueLength, settingCatalog } from "../src/features/settings/settingCatalog";

/**
 * The settings tab's catalog must describe exactly the server's setting keys, with the same type, default, level (scope), tier and
 * limits. There is no endpoint that describes the catalog, so this reads the server's source.
 */
function read(path: string): string {
  return readFileSync(new URL(path, import.meta.url), "utf8").replace(/\r\n/g, "\n");
}

interface ServerSetting {
  key: string;
  type: string;
  defaultValue: string | null;
  scope: string;
  tier: string;
  rest: string;
}

const settingsSource = read("../../DealerPlatform.Settings/SettingsCatalog.cs");

/** `public const int Name = <expression>;` in SettingsCatalog.cs, with products such as `7 * 24 * 60` worked out. */
function intConstant(name: string): number {
  const match = new RegExp(`public const int ${name} = ([0-9 *]+);`).exec(settingsSource);
  expect(match, `SettingsCatalog.${name}`).not.toBeNull();
  return (match?.[1] ?? "").split("*").reduce((product, factor) => product * Number(factor.trim()), 1);
}

function serverCatalog(): ServerSetting[] {
  const keys = read("../../DealerPlatform.Settings/SettingKeys.cs");
  const constants = new Map([...keys.matchAll(/public const string (\w+) = "([^"]+)";/g)].map((m) => [m[1] ?? "", m[2] ?? ""]));
  const start = settingsSource.indexOf("Ordered =");
  expect(start, "SettingsCatalog.Ordered").toBeGreaterThan(-1);
  const list = settingsSource.slice(start, settingsSource.indexOf("];", start));
  // Every entry must match the pattern below: a differently written one would otherwise be skipped silently.
  const entries = list.match(/\bnew\(/g)?.length ?? 0;
  const parsed = [
    ...list.matchAll(/new\(SettingKeys\.(\w+), SettingType\.(\w+), (null|"[^"]*"), SettingScope\.(\w+), EditableBy\.(\w+)([^\n]*)\),?\n/g),
  ];
  expect(parsed.length, "every SettingsCatalog entry was understood").toBe(entries);
  return parsed.map((m) => {
    const key = constants.get(m[1] ?? "");
    expect(key, `SettingKeys.${m[1] ?? ""}`).toBeDefined();
    const rawDefault = m[3] ?? "null";
    return {
      key: key ?? "",
      type: m[2] ?? "",
      defaultValue: rawDefault === "null" ? null : rawDefault.slice(1, -1),
      scope: m[4] ?? "",
      tier: m[5] ?? "",
      rest: m[6] ?? "",
    };
  });
}

describe("settingCatalog", () => {
  const server = serverCatalog();

  it("lists exactly the server's keys", () => {
    expect(server.length).toBeGreaterThan(0);
    expect(settingCatalog.map((d) => d.key).sort()).toEqual(server.map((s) => s.key).sort());
  });

  it.each(server.map((s) => [s.key, s] as const))("%s has the server's type, default, level and tier", (key, s) => {
    const definition = settingCatalog.find((d) => d.key === key);
    expect(definition).toBeDefined();
    expect({ type: definition?.serverType, defaultValue: definition?.defaultValue, scope: definition?.scope, tier: definition?.tier }).toEqual({
      type: s.type,
      defaultValue: s.defaultValue,
      scope: s.scope,
      tier: s.tier,
    });
  });

  it.each(server.map((s) => [s.key, s] as const))("%s has the server's limits", (_key, s) => {
    const control = settingCatalog.find((d) => d.key === s.key)?.control;
    const range = /Range\((\w+), (\w+)\)/.exec(s.rest);
    const maxLength = /MaxLength\((\d+)\)/.exec(s.rest);
    const value = (token: string) => (/^\d+$/.test(token) ? Number(token) : intConstant(token));
    if (range !== null) {
      expect(control?.type).toBe("number");
      if (control?.type === "number") expect([control.min, control.max]).toEqual([value(range[1] ?? ""), value(range[2] ?? "")]);
    } else if (s.type === "Int") {
      throw new Error(`${s.key}: an Int setting without a Range is not expected`);
    }
    if (s.type === "Bool") expect(control?.type).toBe("yesNo");
    if (s.type === "Enum") {
      expect(control?.type).toBe("choice");
      const values = /EnumValues: (\w+)/.exec(s.rest)?.[1] ?? "";
      const list = new RegExp(`${values} = \\[([^\\]]*)\\]`).exec(settingsSource)?.[1] ?? "";
      const serverValues = [...list.matchAll(/"([^"]+)"/g)].map((m) => m[1]);
      if (control?.type === "choice") expect(control.options.map((o) => o.value)).toEqual(serverValues);
    }
    if (s.type === "TimeOfDay") {
      expect(control?.type).toBe("time");
      const earliest = /QuietHoursEarliest = new\((\d+), (\d+)\)/.exec(settingsSource);
      const latest = /QuietHoursLatest = new\((\d+), (\d+)\)/.exec(settingsSource);
      const hhmm = (m: RegExpExecArray | null) => `${(m?.[1] ?? "").padStart(2, "0")}:${(m?.[2] ?? "").padStart(2, "0")}`;
      if (control?.type === "time") {
        expect([control.earliest, control.latest]).toEqual([hhmm(earliest), hhmm(latest)]);
        expect(control.role).toBe(s.rest.includes("QuietHoursStartValid") ? "start" : s.rest.includes("QuietHoursEndValid") ? "end" : "any");
      }
    }
    if (s.rest.includes("WindowsTimeZone")) expect(control?.type).toBe("timeZone");
    if (s.rest.includes("GuidValue")) expect(control?.type).toBe("readOnly");
    if (control?.type === "text") {
      expect(control.maxLength).toBe(maxLength === null ? intConstant("MaxValueLength") : Number(maxLength[1]));
      expect(control.multiline).toBe(s.type === "PostalAddress");
    }
  });

  it("uses the server's longest value", () => {
    expect(maxValueLength).toBe(intConstant("MaxValueLength"));
  });
});
