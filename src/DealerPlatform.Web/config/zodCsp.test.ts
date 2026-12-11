// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

/**
 * Zod's `jitless` switch (src/app/zodCsp.ts) only helps if it runs before any schema is built, and schemas are built when their modules
 * load: main.tsx must import it before the app. Found by the production build check in a real browser (a CSP violation on every page).
 */
describe("Zod's CSP setting is applied first", () => {
  it("Main_imports_it_before_the_app", () => {
    const main = readFileSync(new URL("../src/main.tsx", import.meta.url), "utf8");
    const config = main.indexOf('import "./app/zodCsp";');
    expect(config).toBeGreaterThan(-1);
    expect(config).toBeLessThan(main.indexOf('from "./app/App"'));
  });
});
