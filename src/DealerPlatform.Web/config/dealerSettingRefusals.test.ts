// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

/**
 * The dealer's settings page explains two 403 refusals of `PUT /api/settings/{key}` by their problem title (the only thing that tells
 * them apart). This keeps the titles it maps (`settingRefusalWords` in `features/admin/settings/adminSettingWords.ts`) equal to what
 * the server writes: a title the server no longer sends would silently fall back to the generic words.
 */
function read(path: string): string {
  return readFileSync(new URL(path, import.meta.url), "utf8").replace(/\r\n/g, "\n");
}

const words = read("../src/features/admin/settings/adminSettingWords.ts");
const server = read("../../DealerPlatform.Api/Endpoints/Settings/SettingsEndpoints.cs");

/** The keys of the `settingRefusalWords` object, as written in the source. */
function mappedTitles(): string[] {
  const start = words.indexOf("export const settingRefusalWords");
  const end = words.indexOf("};", start);
  expect(start, "settingRefusalWords").toBeGreaterThan(-1);
  return [...words.slice(start, end).matchAll(/^ {2}"([^"]+)":/gm)].map((m) => m[1] ?? "");
}

describe("dealer setting refusals", () => {
  it("maps exactly the two 403 titles of the settings write", () => {
    expect(mappedTitles()).toEqual(["This setting cannot be changed at your level.", "Tenant-wide settings need crm.configure at every rooftop."]);
  });

  it.each(mappedTitles())("the server still sends %s", (title) => {
    expect(server).toContain(`StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "${title}"`);
  });
});
