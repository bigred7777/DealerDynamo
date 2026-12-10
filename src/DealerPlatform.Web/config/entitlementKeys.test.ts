// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { limitCatalog } from "../src/features/limits/limitCatalog";

/**
 * The contract limits tab's catalog must describe exactly the server's entitlement keys, with the same kind (yes/no or count),
 * default, store-level rule and "supported" flag. There is no endpoint that lists the catalog, so this reads the server's source.
 */
function read(path: string): string {
  return readFileSync(new URL(path, import.meta.url), "utf8").replace(/\r\n/g, "\n");
}

interface ServerKey {
  key: string;
  kind: "yesNo" | "count";
  defaultValue: string;
  groupOnly: boolean;
  unsupported: boolean;
}

function serverCatalog(): ServerKey[] {
  const source = read("../../DealerPlatform.Settings/EntitlementCatalog.cs");
  const constants = new Map([...source.matchAll(/public const string (\w+) = "([^"]+)";/g)].map((m) => [m[1] ?? "", m[2] ?? ""]));
  const start = source.indexOf("Ordered =");
  expect(start, "EntitlementCatalog.Ordered").toBeGreaterThan(-1);
  const list = source.slice(start, source.indexOf("];", start));
  // Every entry must match the pattern below: a differently written one would otherwise be skipped silently.
  const entries = list.match(/\bnew\(/g)?.length ?? 0;
  const parsed = [...list.matchAll(/new\(EntitlementKeys\.(\w+), EntitlementType\.(Bool|Int), "([^"]*)"([^)]*)\)/g)];
  expect(parsed.length, "every entry of EntitlementCatalog.Ordered is parsed").toBe(entries);
  return [...list.matchAll(/new\(EntitlementKeys\.(\w+), EntitlementType\.(Bool|Int), "([^"]*)"([^)]*)\)/g)].map((m) => {
    const key = constants.get(m[1] ?? "");
    expect(key, `EntitlementKeys.${m[1] ?? ""}`).toBeDefined();
    const flags = m[4] ?? "";
    return {
      key: key ?? "",
      kind: m[2] === "Bool" ? "yesNo" : "count",
      defaultValue: m[3] ?? "",
      groupOnly: /TenantLevelOnly:\s*true/.test(flags),
      unsupported: /Supported:\s*false/.test(flags),
    };
  });
}

describe("entitlement keys", () => {
  it("Catalog_matches_the_server", () => {
    const server = serverCatalog();
    expect(server.length).toBeGreaterThan(0);
    expect(Object.keys(limitCatalog).sort()).toEqual(server.map((k) => k.key).sort());
    for (const entry of server) {
      const ours = limitCatalog[entry.key];
      expect(
        { key: entry.key, kind: ours?.kind, defaultValue: ours?.defaultValue, groupOnly: ours?.groupOnly === true, unsupported: ours?.unsupported === true },
        entry.key,
      ).toEqual(entry);
    }
  });
});
