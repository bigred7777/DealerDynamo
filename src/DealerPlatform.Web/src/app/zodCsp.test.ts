import { describe, expect, it } from "vitest";
import { z } from "zod";
import "./zodCsp";

describe("Zod under the Content-Security-Policy", () => {
  it("Schemas_never_compile_code", () => {
    expect(z.config().jitless).toBe(true);

    // A browser under `script-src 'self'` refuses `new Function`: count every attempt while a schema is built and used.
    const realFunction = globalThis.Function;
    let attempts = 0;
    const refused = function refusedFunction() {
      attempts++;
      throw new EvalError("Refused to evaluate a string as JavaScript");
    } as unknown as FunctionConstructor;
    globalThis.Function = refused;
    try {
      const schema = z.object({ name: z.string().trim().min(1), count: z.number().int() });
      expect(schema.parse({ name: " Demo ", count: 2 })).toEqual({ name: "Demo", count: 2 });
      expect(schema.safeParse({ name: "", count: 1.5 }).success).toBe(false);
    } finally {
      globalThis.Function = realFunction;
    }
    expect(attempts).toBe(0);
  });
});
