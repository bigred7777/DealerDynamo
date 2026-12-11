// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { serverSegments } from "./proxy";

/**
 * The first path segments the server keeps for itself (`SpaHosting.ReservedPrefixes`) must be the ones the dev proxy sends to the API
 * (`config/proxy.ts`) and the ones a sign-in never returns to (`src/app/returnPath.ts`). Read from the sources, since the server's list
 * is C# and the return-path list is private to its module.
 */
function read(path: string): string {
  return readFileSync(new URL(path, import.meta.url), "utf8").replace(/\r\n/g, "\n");
}

function quotedIn(source: string, start: string, end: string): string[] {
  const from = source.indexOf(start);
  expect(from, start).toBeGreaterThan(-1);
  const list = source.slice(from, source.indexOf(end, from));
  return [...list.matchAll(/"\/?([a-z]+)"/g)].map((m) => m[1] ?? "");
}

describe("reserved prefixes", () => {
  it("The_server_the_dev_proxy_and_the_return_path_reserve_the_same_segments", () => {
    const server = quotedIn(read("../../DealerPlatform.Api/Hosting/SpaHosting.cs"), "ReservedPrefixes =", "];");
    const returnPath = quotedIn(read("../src/app/returnPath.ts"), "const serverSegments", "]);");
    expect(server.length).toBeGreaterThan(0);
    expect([...serverSegments].sort()).toEqual([...server].sort());
    expect([...returnPath].sort()).toEqual([...server].sort());
  });
});
