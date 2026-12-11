// @vitest-environment node
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * Plan 7 Task 7 moved the pure pieces of the staff console's settings tab that the dealer area shares (the value rules, the failure
 * words, the value input, the time zones) to `src/features/shared/`, re-exported from their old modules. The staff tab keeps reading
 * and writing through `/ops` only (`settingsOpsOnly.test.ts`, unchanged); this checks the other half: the staff tab takes nothing from
 * the dealer area, and the shared modules make no request and name no impersonation header, so sharing them cannot move a staff
 * write onto the dealer's endpoints or the other way round.
 */
const src = fileURLToPath(new URL("../src/features", import.meta.url));
const sourceFiles = (folder: string) => readdirSync(join(src, folder)).filter((name) => /\.tsx?$/.test(name) && !/\.test\.tsx?$/.test(name));
const sharedSettingModules = ["settingValues.ts", "settingFailure.ts", "SettingValueField.tsx", "timeZones.ts"];

describe("staff settings screens", () => {
  it("Staff_settings_screens_are_unchanged", () => {
    for (const name of sourceFiles("settings")) {
      const source = readFileSync(join(src, "settings", name), "utf8");
      expect(source, `settings/${name}`).not.toMatch(/["']\.\.\/admin\//);
    }
    for (const name of sharedSettingModules) {
      const source = readFileSync(join(src, "shared", name), "utf8");
      expect(source, `shared/${name}`).not.toMatch(/["'`]\/(api|ops)\//);
      expect(source, `shared/${name}`).not.toMatch(/X-Impersonat/i);
      expect(source, `shared/${name}`).not.toMatch(/readApi|useAppMutation|useAdminMutation|useAdminQuery|useQuery|["']\.\.\/admin\//);
    }
  });

  it("re-exports the moved pieces from their old modules", () => {
    expect(readFileSync(join(src, "settings", "settingForm.ts"), "utf8")).toContain('from "../shared/settingValues"');
    expect(readFileSync(join(src, "settings", "settingErrors.ts"), "utf8")).toContain('from "../shared/settingFailure"');
    expect(readFileSync(join(src, "dealers", "timeZones.ts"), "utf8")).toContain('export * from "../shared/timeZones"');
  });
});
