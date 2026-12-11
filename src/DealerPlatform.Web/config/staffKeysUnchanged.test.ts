// @vitest-environment node
import { readdirSync, readFileSync, statSync } from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * Plan 7 Task 8 moved what the staff console's keys form and the dealer's share (the field rules, the one-request hand-over and the
 * clearing after every submit, the field set, the SendGrid permissions) to `src/features/shared/`. The staff form keeps its own
 * words, endpoint and tests (byte for byte); this checks the rest: the staff side takes nothing from the dealer area, the rules live
 * in one place, and the shared modules make no request and name no impersonation header. Imports are resolved to files
 * (`path.resolve`), so no spelling of a path slips past.
 */
const features = fileURLToPath(new URL("../src/features", import.meta.url));
const admin = join(features, "admin");

function sourceFiles(folder: string): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name);
    if (statSync(path).isDirectory()) return sourceFiles(path);
    return /\.tsx?$/.test(name) && !/\.test\.tsx?$/.test(name) ? [path] : [];
  });
}

/** Every module a file imports or re-exports (static, side-effect and dynamic), resolved to an absolute path without extension. */
function importsOf(file: string): string[] {
  const source = readFileSync(file, "utf8");
  const specifiers = [
    ...source.matchAll(/\b(?:import|export)\s[^"'`;]*?\bfrom\s*["']([^"']+)["']/g),
    ...source.matchAll(/\bimport\s*["']([^"']+)["']/g),
    ...source.matchAll(/\bimport\s*\(\s*["']([^"']+)["']\s*\)/g),
  ].map((m) => m[1] ?? "");
  return specifiers.filter((s) => s.startsWith(".")).map((s) => resolve(dirname(file), s).replace(/\.(tsx?|js)$/, ""));
}

const inAdmin = (path: string) => !relative(admin, path).startsWith("..");
const shared = (name: string) => join(features, "shared", name);
const sharedKeyModules = ["providerKeys.ts", "useProviderKeyForm.ts", "ProviderKeyFields.tsx", "sendGridPermissions.ts"].map(shared);
const staffForm = join(features, "onboarding", "ConnectionKeysForm.tsx");

describe("staff keys form", () => {
  it("Staff_keys_form_is_unchanged", () => {
    // The staff form uses the shared pieces...
    const formImports = importsOf(staffForm);
    expect(formImports).toContain(shared("ProviderKeyFields"));
    expect(formImports).toContain(shared("useProviderKeyForm"));
    expect(importsOf(join(features, "onboarding", "connectionKeys.ts"))).toContain(shared("providerKeys"));
    expect(importsOf(join(features, "onboarding", "email", "own", "permissions.ts"))).toContain(shared("sendGridPermissions"));
    // ...and nothing on the staff side comes from the dealer area.
    for (const file of sourceFiles(join(features, "onboarding"))) {
      for (const target of importsOf(file)) expect(inAdmin(target), `${relative(features, file)} imports ${relative(features, target)}`).toBe(false);
    }
  });

  it("keeps the key rules and the hand-over in one place", () => {
    const definitions = sourceFiles(features).filter((file) => /\b(twilioKeysSchema|sendGridKeysSchema)\s*=|\boutgoing\s*=\s*useRef/.test(readFileSync(file, "utf8")));
    expect(definitions.map((file) => relative(features, file))).toEqual([join("shared", "providerKeys.ts"), join("shared", "useProviderKeyForm.ts")]);
  });

  it("shares modules that make no request and name no impersonation header", () => {
    for (const file of sharedKeyModules) {
      const source = readFileSync(file, "utf8");
      expect(source, file).not.toMatch(/["'`]\/(api|ops)\//);
      expect(source, file).not.toMatch(/X-Impersonat/i);
      expect(source, file).not.toMatch(/readApi|useAppMutation|useAdminMutation|useAdminQuery|useQuery|useMutation/);
      for (const target of importsOf(file)) {
        expect(inAdmin(target), `${file} imports ${target}`).toBe(false);
        expect(target, `${file} imports ${target}`).not.toMatch(/[/\\]api[/\\]/);
      }
    }
  });
});
