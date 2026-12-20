// @vitest-environment node
import { readdirSync, readFileSync, statSync } from "node:fs";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * The lint rule against another feature's modules (`otherFeature(depth)` in eslint.config.js) matches the import as written, so a
 * spelling with dot segments (`../../admin/../dealers/x`, `../.././dealers/x`) slips past it. This resolves every relative import
 * (`path.resolve`) and checks where it lands: the dealer area only in itself, `src/features/shared/` and the pure modules the rule
 * allows; view as the dealer only in what it uses today; and nothing under `src/features/shared/` makes a request or names the
 * impersonation helpers. Test files are left out, as the lint rule leaves them out.
 */
const src = fileURLToPath(new URL("../src", import.meta.url));
const features = join(src, "features");

function sourceFiles(folder: string): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name);
    if (statSync(path).isDirectory()) return sourceFiles(path);
    return /\.tsx?$/.test(name) && !/\.test\.tsx?$/.test(name) ? [path] : [];
  });
}

/** Every relative module a source imports or re-exports (static, side-effect and dynamic), resolved, without extension. */
function importsIn(file: string, source: string): string[] {
  const specifiers = [
    ...source.matchAll(/\b(?:import|export)\s[^"'`;]*?\bfrom\s*["']([^"']+)["']/g),
    ...source.matchAll(/\bimport\s*["']([^"']+)["']/g),
    ...source.matchAll(/\bimport\s*\(\s*["']([^"']+)["']\s*\)/g),
  ].map((m) => m[1] ?? "");
  return specifiers.filter((s) => s.startsWith(".")).map((s) => resolve(dirname(file), s).replace(/\.(tsx?|js)$/, ""));
}

/** A path under src/features, with "/" separators ("dealers/useDealer"); outside it, from src ("../api/client"). */
const featurePath = (path: string) => relative(features, path).split(sep).join("/");
const within = (folder: string) => (target: string) => target === folder || target.startsWith(`${folder}/`);

/** The pure modules the lint rule lets the dealer area use (`sharedFeatureModules` in eslint.config.js). */
const adminAllowedModules = ["limits/limitCatalog", "limits/limitRows", "onboarding/stepCatalog", "settings/settingCatalog", "settings/settingRows"];
/** What view as the dealer imports from other features today: the area it shows, and the staff dealer read it starts from. */
const viewAsAllowedModules = [
  "admin/area/AdminAreaContext",
  "admin/area/AdminAreaProvider",
  "admin/area/AdminShell",
  "admin/area/sessionEnd",
  "admin/area/useAdminOverview",
  "dealers/useDealer",
];
/** Files under src/features/shared that import readApi, useAppMutation or api/impersonation today: none. */
const sharedRequestFiles: string[] = [];
const requestModules = ["../api/useAppMutation", "../api/impersonation"];

/** Each import of `folder`'s source files that lands in another feature and is not allowed, as "file -> target". */
function strayImports(folder: string, allowed: (target: string) => boolean, files: { file: string; source: string }[]): string[] {
  return files.flatMap(({ file, source }) =>
    importsIn(file, source)
      .map(featurePath)
      .filter((target) => !target.startsWith("../") && !within(folder)(target) && !allowed(target))
      .map((target) => `${featurePath(file)} -> ${target}`),
  );
}

/** The files of `files` that import readApi, useAppMutation or the impersonation helpers, however the path is spelled. */
function requestImporters(files: { file: string; source: string }[]): string[] {
  return files
    .filter(({ file, source }) => /\breadApi\b/.test(source) || importsIn(file, source).map(featurePath).some((target) => requestModules.includes(target)))
    .map(({ file }) => featurePath(file));
}

const read = (folder: string) => sourceFiles(join(features, folder)).map((file) => ({ file, source: readFileSync(file, "utf8") }));
const adminAllowed = (target: string) => within("shared")(target) || adminAllowedModules.includes(target);
const viewAsAllowed = (target: string) => viewAsAllowedModules.includes(target);

describe("feature imports", () => {
  it("The_dealer_area_imports_no_other_feature_outside_the_allow_list", () => {
    expect(strayImports("admin", adminAllowed, read("admin"))).toEqual([]);
  });

  it("The_dealer_area_imports_nothing_from_chat_and_asks_chat_for_nothing", () => {
    // Chat plan Task 8: the administration menu's chat entry is a slot the route table fills; the area itself knows nothing of chat.
    const fromChat = (files: { file: string; source: string }[]) =>
      files.flatMap(({ file, source }) =>
        importsIn(file, source)
          .map(featurePath)
          .filter(within("chat"))
          .map((target) => `${featurePath(file)} -> ${target}`),
      );
    const admin = read("admin");
    expect(fromChat(admin)).toEqual([]);
    expect(admin.filter(({ source }) => /\/api\/chat\b/.test(source)).map(({ file }) => featurePath(file))).toEqual([]);
    // The check sees an import of chat however it is spelled.
    const scratch = [{ file: join(features, "admin", "area", "Scratch.tsx"), source: 'import { x } from "../../dealers/../chat/dealer/AdminChatEntry";' }];
    expect(fromChat(scratch)).toEqual(["admin/area/Scratch.tsx -> chat/dealer/AdminChatEntry"]);
  });

  it("View_as_imports_only_what_it_uses_today_from_other_features", () => {
    expect(strayImports("viewas", viewAsAllowed, read("viewas"))).toEqual([]);
  });

  it("Shared_modules_import_no_request_helpers_except_the_files_listed", () => {
    expect(requestImporters(read("shared"))).toEqual(sharedRequestFiles);
  });

  it("Shared_chat_pieces_import_neither_area", () => {
    // The shared pieces (src/features/chat and its parts/) serve the dealership area (chat/dealer) and the staff pages (chat/staff):
    // they never import either, so nothing of one audience reaches the other through them.
    const shared = read("chat").filter(({ file }) => {
      const path = featurePath(file);
      return !within("chat/dealer")(path) && !within("chat/staff")(path);
    });
    expect(shared.length).toBeGreaterThan(5);
    const stray = shared.flatMap(({ file, source }) =>
      importsIn(file, source)
        .map(featurePath)
        .filter((target) => within("chat/dealer")(target) || within("chat/staff")(target))
        .map((target) => `${featurePath(file)} -> ${target}`),
    );
    expect(stray).toEqual([]);
  });

  it("The_crm_area_imports_only_itself_shared_app_api_and_ui", () => {
    // CRM daily work: the area imports no other feature (outside src/features only src/app, src/api and src/ui are reached, which
    // `strayImports` does not judge); chat comes in through the route table's slot.
    const crm = read("crm");
    expect(crm.length).toBeGreaterThan(10);
    expect(strayImports("crm", within("shared"), crm)).toEqual([]);
    const outside = crm.flatMap(({ file, source }) =>
      importsIn(file, source)
        .map((target) => relative(src, target).split(sep).join("/"))
        .filter((target) => !/^(features\/(crm|shared)|app|api|ui)(\/|$)/.test(target))
        .map((target) => `${featurePath(file)} -> ${target}`),
    );
    expect(outside).toEqual([]);
    // The check sees a stray import however it is spelled.
    const scratch = [{ file: join(features, "crm", "area", "Scratch.tsx"), source: 'import { x } from "../../shared/../chat/dealer/AdminChatEntry";' }];
    expect(strayImports("crm", within("shared"), scratch)).toEqual(["crm/area/Scratch.tsx -> chat/dealer/AdminChatEntry"]);
  });

  it("Admin_and_chat_import_nothing_from_crm", () => {
    const fromCrm = (files: { file: string; source: string }[]) =>
      files.flatMap(({ file, source }) =>
        importsIn(file, source)
          .map(featurePath)
          .filter(within("crm"))
          .map((target) => `${featurePath(file)} -> ${target}`),
      );
    expect(fromCrm([...read("admin"), ...read("chat"), ...read("viewas")])).toEqual([]);
    expect(read("admin").filter(({ source }) => /\/api\/crm\b/.test(source)).map(({ file }) => featurePath(file))).toEqual([]);
    const scratch = [{ file: join(features, "admin", "area", "Scratch.tsx"), source: 'import { x } from "../../dealers/../crm/area/CrmEntry";' }];
    expect(fromCrm(scratch)).toEqual(["admin/area/Scratch.tsx -> crm/area/CrmEntry"]);
  });

  it("Dot_segment_spellings_are_resolved_before_they_are_judged", () => {
    // Scratch sources (never written to disk) with each spelling the lint rule lets through.
    const scratch = (folder: string, imports: string[]) => [
      { file: join(features, folder, "area", "Scratch.tsx"), source: imports.map((s, i) => `import { x${String(i)} } from "${s}";`).join("\n") },
    ];
    const bad = ["../../../features/dealers/x", "../../admin/../dealers/x", "../../shared/../dealers/x", "../.././dealers/x"];
    expect(strayImports("admin", adminAllowed, scratch("admin", bad))).toEqual(bad.map(() => "admin/area/Scratch.tsx -> dealers/x"));
    expect(strayImports("viewas", viewAsAllowed, scratch("viewas", ["../../admin/../dealers/DealerLayout"]))).toEqual(["viewas/area/Scratch.tsx -> dealers/DealerLayout"]);
    // Allowed targets stay allowed however they are spelled.
    expect(strayImports("admin", adminAllowed, scratch("admin", ["../../dealers/../shared/contract", "../.././limits/limitRows"]))).toEqual([]);
    const shared = [
      { file: join(features, "shared", "Scratch.ts"), source: 'import { useAppMutation } from "../../api/./useAppMutation";' },
      { file: join(features, "shared", "Other.ts"), source: 'import { x } from "../admin/../../api/impersonation";' },
      { file: join(features, "shared", "Reader.ts"), source: 'import { readApi } from "../../api/client";' },
    ];
    expect(requestImporters(shared)).toEqual(["shared/Scratch.ts", "shared/Other.ts", "shared/Reader.ts"]);
  });
});
