import { describe, expect, it } from "vitest";
import { adminPages, paths, routePatterns } from "./paths";

const id = "00000000-0000-4000-8000-000000000001";

describe("dealer area paths", () => {
  it("Both_trees_list_the_overview_and_the_same_seven_pages", () => {
    expect(adminPages.map((entry) => entry.label)).toEqual([
      "Overview",
      "People",
      "Onboarding progress",
      "Messaging providers",
      "Messaging settings",
      "Contract and limits",
      "Usage",
      "History",
    ]);
    expect(adminPages.map((entry) => paths.admin[entry.page])).toEqual([
      "/admin",
      "/admin/people",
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

  it("People_has_an_invite_page_and_a_page_per_person_in_both_trees", () => {
    const person = "00000000-0000-4000-8000-0000000f0002";
    expect(paths.admin.invitePerson).toBe("/admin/people/invite");
    expect(paths.admin.person(person)).toBe(`/admin/people/${person}`);
    expect(paths.viewAs(id).invitePerson).toBe(`/view-as/${id}/people/invite`);
    expect(paths.viewAs(id).person(person)).toBe(`/view-as/${id}/people/${person}`);
    // An odd id cannot change the path's shape.
    expect(paths.admin.person("a/b")).toBe("/admin/people/a%2Fb");
    // The child routes the area mounts for them (Task 5), relative to the area.
    expect(routePatterns.adminInvitePerson).toBe("people/invite");
    expect(routePatterns.adminPerson).toBe("people/:userId");
  });

  it("encodes the tenant id so an odd value cannot change the path's shape", () => {
    expect(paths.viewAs("a/b").overview).toBe("/view-as/a%2Fb");
  });
});
