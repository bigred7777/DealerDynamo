// @vitest-environment node
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { impersonateTenantHeader, impersonationHeaderAllowList, impersonationSessionHeader } from "../src/api/impersonation";

/**
 * The client's impersonation header allow-list (src/api/impersonation.ts) is exactly the set of operations whose OpenAPI entry
 * documents both headers: the server's transformer documents them on the reads and on the endpoints marked for impersonated writes.
 * Nothing more (a header the server would refuse) and nothing less (an operation added on the server must be added here on purpose).
 */
const document = JSON.parse(readFileSync(fileURLToPath(new URL("../openapi/v1.json", import.meta.url)), "utf8")) as {
  paths: Record<string, Record<string, { parameters?: { name?: string; in?: string }[] }>>;
};
const methods = ["get", "put", "post", "delete", "patch", "head", "options"];

function documented(): string[] {
  const found: string[] = [];
  for (const [path, item] of Object.entries(document.paths)) {
    for (const [method, operation] of Object.entries(item)) {
      if (!methods.includes(method)) continue;
      const headers = (operation.parameters ?? []).filter((p) => p.in === "header").map((p) => p.name);
      const tenant = headers.includes(impersonateTenantHeader);
      const session = headers.includes(impersonationSessionHeader);
      // An operation documents both or neither.
      expect(tenant, `${method.toUpperCase()} ${path}`).toBe(session);
      if (tenant) found.push(`${method.toUpperCase()} ${path}`);
    }
  }
  return found.sort();
}

const allowList = impersonationHeaderAllowList.map((entry) => `${entry.method} ${entry.path}`).sort();

describe("the impersonation header allow-list", () => {
  it("Allow_list_equals_the_operations_that_document_the_headers", () => {
    expect(allowList).toEqual(documented());
  });

  it("Allow_list_holds_twelve_operations_and_neither_the_key_write_nor_the_clear", () => {
    expect(allowList).toHaveLength(12);
    expect(allowList).not.toContain("PUT /api/admin/connections/{connectionId}/secret");
    expect(allowList).not.toContain("DELETE /api/settings/{key}");
    expect(allowList.filter((entry) => !entry.startsWith("GET "))).toEqual(["PUT /api/settings/{key}"]);
    expect(allowList.every((entry) => / \/api\/(admin\/|settings($|\/))/.test(entry))).toBe(true);
  });

  it("Allow_list_holds_the_two_People_reads_and_none_of_the_five_People_writes", () => {
    expect(allowList).toContain("GET /api/admin/people");
    expect(allowList).toContain("GET /api/admin/people/options");
    const writes = [
      "POST /api/admin/people",
      "PUT /api/admin/people/{id}",
      "POST /api/admin/people/{id}/invitation",
      "POST /api/admin/people/{id}/deactivate",
      "POST /api/admin/people/{id}/reactivate",
    ];
    for (const write of writes) {
      const [method = "", path = ""] = write.split(" ");
      // Each write exists on the server and documents neither header, and is not on the list.
      const operation = document.paths[path]?.[method.toLowerCase()];
      expect(operation, write).toBeDefined();
      expect((operation?.parameters ?? []).map((p) => p.name), write).not.toContain(impersonateTenantHeader);
      expect(allowList).not.toContain(write);
    }
  });

  it("The_key_write_and_the_clear_exist_and_document_neither_header", () => {
    const secret = document.paths["/api/admin/connections/{connectionId}/secret"]?.["put"];
    const clear = document.paths["/api/settings/{key}"]?.["delete"];
    for (const operation of [secret, clear]) {
      expect(operation).toBeDefined();
      expect((operation?.parameters ?? []).map((p) => p.name)).not.toContain(impersonateTenantHeader);
    }
  });
});
