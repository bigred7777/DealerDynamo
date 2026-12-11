// @vitest-environment node
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { ESLint } from "eslint";
import { describe, expect, it } from "vitest";

/**
 * The dealer administration area (src/features/admin, every folder under it) talks to the dealer's own endpoints only:
 * `/api/admin/...` and `/api/settings`. It never calls `/ops` (staff work in the staff console) or any other `/api` path, and never
 * names an impersonation header: the area's hooks add them, from src/api/impersonation.ts. ESLint keeps every other way of making
 * a request out of the area's screens; the probes below prove that rule at real file paths.
 */
const root = fileURLToPath(new URL("..", import.meta.url));
const folder = join(root, "src/features/admin");

function sources(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return sources(path);
    return /\.tsx?$/.test(entry.name) && !/\.test\.tsx?$/.test(entry.name) ? [path] : [];
  });
}

describe("the dealer administration area's paths", () => {
  const files = sources(folder).map((path) => relative(root, path));

  it("has source files to check", () => {
    expect(files.length).toBeGreaterThan(5);
  });

  it("Admin_area_files_are_at_most_three_folders_deep (the lint rule on other features covers those depths)", () => {
    for (const file of files) expect(relative("src/features/admin", file).split(/[\\/]/).length, file).toBeLessThanOrEqual(3);
  });

  it.each(files)("Admin_area_calls_only_its_own_endpoints: %s", (file) => {
    const source = readFileSync(join(root, file), "utf8");
    const paths = [...source.matchAll(/["'`](\/(?:api|ops)(?:\/[^"'`]*)?)["'`]/g)].map((m) => m[1] ?? "");
    for (const path of paths) expect(path, `${file}: ${path}`).toMatch(/^\/api\/(admin\/|settings(\/|$))/);
    expect(source).not.toMatch(/X-Impersonat/i);
  });
});

describe("ESLint keeps requests in the area's two hooks", () => {
  const eslint = new ESLint({ cwd: root });
  const rules = ["no-restricted-imports", "no-restricted-syntax"];
  const screen = "src/features/admin/area/useAdminOverview.ts";
  const hook = "src/features/admin/area/useAdminQuery.ts";
  const slow = 120_000;

  async function restrictions(filePath: string, source: string): Promise<string[]> {
    expect(existsSync(join(root, filePath)), filePath).toBe(true);
    const [result] = await eslint.lintText(source, { filePath });
    const messages = result?.messages ?? [];
    expect(messages.filter((message) => message.fatal === true)).toEqual([]);
    return messages.filter((message) => message.ruleId !== null && rules.includes(message.ruleId)).map((message) => `${message.ruleId ?? ""}: ${message.message}`);
  }

  it.each([
    ["readApi", 'import { readApi } from "../../../api/client";\nvoid readApi;\n'],
    ["the client's types", 'import type { ApiClient } from "../../../api/client";\nexport type T = ApiClient;\n'],
    ["useAppMutation", 'import { useAppMutation } from "../../../api/useAppMutation";\nvoid useAppMutation;\n'],
    ["useAppMutation with a dot segment", 'import { useAppMutation } from "../../../api/./useAppMutation.ts";\nvoid useAppMutation;\n'],
    ["the impersonation helpers", 'import { impersonationHeaders } from "../../../api/impersonation";\nvoid impersonationHeaders;\n'],
    ["useQuery", 'import { useQuery } from "@tanstack/react-query";\nvoid useQuery;\n'],
    ["useQueries", 'import { useQueries } from "@tanstack/react-query";\nvoid useQueries;\n'],
    ["useSuspenseQuery", 'import { useSuspenseQuery } from "@tanstack/react-query";\nvoid useSuspenseQuery;\n'],
    ["useInfiniteQuery", 'import { useInfiniteQuery } from "@tanstack/react-query";\nvoid useInfiniteQuery;\n'],
    ["useMutation", 'import { useMutation } from "@tanstack/react-query";\nvoid useMutation;\n'],
  ])("Admin_screens_cannot_import %s", async (_, source) => {
    const messages = await restrictions(screen, source);
    expect(messages).toHaveLength(1);
    expect(messages[0]).toContain("useAdminQuery");
  }, slow);

  it.each([
    ["useAppMutation", 'export const load = () => import("../../../api/useAppMutation");\n'],
    ["the impersonation helpers", 'export const load = () => import("../../../api/impersonation");\n'],
    ["the client", 'export const load = () => import("../../../api/client");\n'],
  ])("Admin_screens_cannot_load %s with import()", async (_, source) => {
    expect(await restrictions(screen, source)).toHaveLength(1);
  }, slow);

  it("Admin_screens_have_no_real_clock", async () => {
    expect(await restrictions(screen, "export const now = new Date();\n")).toHaveLength(1);
    expect(await restrictions(screen, "export const now = Date.now();\n")).toHaveLength(1);
    expect(await restrictions(hook, "export const now = Date.now();\n")).toHaveLength(1);
  }, slow);

  it("Admin_screens_may_use_the_area_hooks_and_the_query_client", async () => {
    const source =
      'import { useQueryClient } from "@tanstack/react-query";\nimport { useAdminQuery } from "./useAdminQuery";\nimport { useAdminMutation } from "./useAdminMutation";\nvoid useQueryClient;\nvoid useAdminQuery;\nvoid useAdminMutation;\n';
    expect(await restrictions(screen, source)).toEqual([]);
  }, slow);

  it("The_two_hooks_may_use_readApi_useAppMutation_and_the_helpers", async () => {
    const source =
      'import { readApi } from "../../../api/client";\nimport { useAppMutation } from "../../../api/useAppMutation";\nimport { impersonationHeaders } from "../../../api/impersonation";\nvoid readApi;\nvoid useAppMutation;\nvoid impersonationHeaders;\n';
    expect(await restrictions(hook, source)).toEqual([]);
    expect(await restrictions("src/features/admin/area/useAdminMutation.ts", source)).toEqual([]);
  }, slow);

  it.each([
    ["setQueryDefaults", "export const f = (c: { setQueryDefaults: () => void }) => { c.setQueryDefaults(); };\n"],
    ["setMutationDefaults", "export const f = (c: { setMutationDefaults: () => void }) => { c.setMutationDefaults(); };\n"],
    ["setDefaultOptions", 'export const f = (c: { setDefaultOptions: () => void }) => { c["setDefaultOptions"](); };\n'],
  ])("Admin_area_never_sets_query_defaults: %s", async (_, source) => {
    expect(await restrictions(screen, source)).toHaveLength(1);
    expect(await restrictions(hook, source)).toHaveLength(1);
  }, slow);

  it.each([
    ["the staff console's dealer read", 'import { useDealer } from "../../dealers/useDealer";\nvoid useDealer;\n'],
    ["the staff settings read", 'import { useSettings } from "../../settings/useSettings";\nvoid useSettings;\n'],
    ["the onboarding wizard", 'import * as wizard from "../../onboarding/useOnboarding";\nvoid wizard;\n'],
    ["a staff form module", 'import * as form from "../../settings/settingForm";\nvoid form;\n'],
    ["the onboarding status model", 'import * as status from "../../onboarding/onboardingStatus";\nvoid status;\n'],
  ])("Admin_area_cannot_import_another_feature: %s", async (_, source) => {
    expect(await restrictions(screen, source)).toHaveLength(1);
    expect(await restrictions(hook, source)).toHaveLength(1);
  }, slow);

  it.each([
    ["the setting catalog", 'import { settingCatalog } from "../../settings/settingCatalog";\nvoid settingCatalog;\n'],
    ["the setting rows", 'import * as rows from "../../settings/settingRows";\nvoid rows;\n'],
    ["the limit catalog", 'import * as limits from "../../limits/limitCatalog";\nvoid limits;\n'],
    ["the limit rows", 'import * as rows from "../../limits/limitRows.ts";\nvoid rows;\n'],
    ["the onboarding step catalog", 'import { serverStepsInMode } from "../../onboarding/stepCatalog";\nvoid serverStepsInMode;\n'],
    ["a shared piece", 'import * as shared from "../../shared/keysForm";\nvoid shared;\n'],
    ["another page of the area", 'import * as page from "../settings/DealerSettingsPage";\nvoid page;\n'],
    ["the ui primitives", 'import * as ui from "../../../ui";\nvoid ui;\n'],
  ])("Admin_area_may_import %s", async (_, source) => {
    expect(await restrictions(screen, source)).toEqual([]);
  }, slow);
});
