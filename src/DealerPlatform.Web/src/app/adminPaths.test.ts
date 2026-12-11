import { describe, expect, it } from "vitest";
import { adminPages, paths, routePatterns } from "./paths";

const id = "00000000-0000-4000-8000-000000000001";

describe("dealer area paths", () => {
  it("Both_trees_list_the_overview_and_the_same_six_pages", () => {
    expect(adminPages.map((entry) => entry.label)).toEqual([
      "Overview",
      "Onboarding progress",
      "Messaging providers",
      "Messaging settings",
      "Contract and limits",
      "Usage",
      "History",
    ]);
    expect(Object.values(paths.admin)).toEqual([
      "/admin",
      "/admin/onboarding",
      "/admin/providers",
      "/admin/settings",
      "/admin/limits",
      "/admin/usage",
      "/admin/history",
    ]);
    const viewAs = paths.viewAs(id);
    expect(Object.keys(viewAs)).toEqual(Object.keys(paths.admin));
    for (const entry of adminPages) {
      expect(viewAs[entry.page]).toBe(paths.admin[entry.page].replace(/^\/admin/, `/view-as/${id}`));
    }
    expect(routePatterns.admin).toBe("/admin");
    expect(routePatterns.viewAs).toBe("/view-as/:tenantId");
  });

  it("encodes the tenant id so an odd value cannot change the path's shape", () => {
    expect(paths.viewAs("a/b").overview).toBe("/view-as/a%2Fb");
  });
});
