import { describe, expectTypeOf, it } from "vitest";
import type { paths } from "./schema";

describe("generated API types", () => {
  it("generated_types_expose_known_operations", () => {
    // Compile-time checks: `npm run typecheck` fails if either operation disappears from the generated schema.
    expectTypeOf<paths["/ops/tenants"]["get"]>().not.toBeNever();
    expectTypeOf<paths["/api/account/login"]["post"]>().not.toBeNever();
    expectTypeOf<paths["/ops/tenants"]["get"]>().toHaveProperty("responses");
    expectTypeOf<paths["/api/account/login"]["post"]>().toHaveProperty("responses");
  });
});
