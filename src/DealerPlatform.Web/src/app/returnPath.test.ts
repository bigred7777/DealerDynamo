import { describe, expect, it } from "vitest";
import {
  clearReturnPath,
  destinationFor,
  homeFor,
  isCrmAreaPath,
  isAuthPath,
  pauseGuardedPaths,
  rememberGuardedPath,
  rememberReturnPath,
  resumeGuardedPaths,
  returnPathFor,
  safeReturnPath,
} from "./returnPath";

const staff = { role: "staff", id: "test-operator-1" } as const;

describe("returnPath", () => {
  it.each([
    ["/dealers", "/dealers"],
    ["/dealers?status=trial#list", "/dealers?status=trial#list"],
    ["/dealers/test-id/users", "/dealers/test-id/users"],
    ["/dealers/Caf%C3%A9", "/dealers/Caf%C3%A9"],
  ])("keeps the in-app path %s", (path, expected) => {
    expect(safeReturnPath(path)).toBe(expected);
  });

  it.each([
    // Another origin, written in different ways.
    "//evil.example.com/steal",
    "/\\evil.example.com",
    "\\\\evil.example.com",
    "https://evil.example.com/",
    "javascript:alert(1)",
    "dealers",
    "",
    // Paths that only become "//host" once normalised.
    "/.//evil.example.com",
    "/a/..//evil.example.com",
    "/%2e%2e//evil.example.com",
    "/./\\evil.example.com",
    "/x/../\\evil.example.com",
    // Whitespace and control characters.
    "/\t/evil.example.com",
    "/dea\nlers",
    "/dealers\r",
    " /dealers",
    "\t/dealers",
    "/dealers\u0000",
    "/dealers\u007f",
    "/dealers page",
    // The sign-in and account pages, however written.
    "/sign-in",
    "/sign-in/two-factor",
    "/sign-in/recovery?x=1",
    "/account/reset-password",
    "/account/accept-invite",
    "/account/authenticator",
    "/account/forgot-password",
    "/SIGN-IN",
    "/%73ign-in",
    "/%61ccount/authenticator",
    // Segments that do not decode.
    "/dealers/%E0%A4%A",
    // Server-owned prefixes.
    "/api/account/logout",
    "/API/me",
    "/ops/tenants",
    "/openapi/v1.json",
    "/intake/test",
    "/webhooks/test",
    "/u/test-link",
    "/health",
    "/hubs/test",
    "/%61pi/me",
    // A dot in the last segment: the server treats it as a file.
    "/dealers/report.csv",
    "/favicon.ico",
  ])("refuses %j", (path) => {
    expect(safeReturnPath(path)).toBeUndefined();
  });

  it("Home_is_the_start_page_of_each_kind_of_account", () => {
    expect(homeFor(staff)).toBe("/dealers");
    expect(homeFor({ role: "dealerUser", id: "u", admin: true })).toBe("/admin");
    expect(homeFor({ role: "dealerUser", id: "u", admin: true, crm: "full" })).toBe("/admin");
    expect(homeFor({ role: "dealerUser", id: "u", crm: "full" })).toBe("/crm");
    expect(homeFor({ role: "dealerUser", id: "u", crm: "customers" })).toBe("/chat");
    expect(homeFor({ role: "dealerUser", id: "u", crm: "none" })).toBe("/chat");
    expect(homeFor({ role: "dealerUser", id: "u" })).toBe("/chat");
  });

  it("A_remembered_crm_path_is_offered_only_to_an_account_with_crm_access", () => {
    expect(isCrmAreaPath("/CRM/tasks?x=1")).toBe(true);
    expect(isCrmAreaPath("/crmx")).toBe(false);
    rememberReturnPath({ pathname: "/crm/tasks", search: "", hash: "" }, "dealerUser", "u");
    expect(returnPathFor({ role: "dealerUser", id: "u", crm: "full" })).toBe("/crm/tasks");
    expect(returnPathFor({ role: "dealerUser", id: "u", crm: "customers" })).toBe("/crm/tasks");
    expect(returnPathFor({ role: "dealerUser", id: "u", crm: "none" })).toBeUndefined();
    expect(destinationFor({ role: "dealerUser", id: "u" })).toBe("/chat");
  });

  it("tells sign-in and account pages apart as the router matches them", () => {
    expect(isAuthPath("/%73ign-in")).toBe(true);
    expect(isAuthPath("/Account/x")).toBe(true);
    expect(isAuthPath("/sign-inx")).toBe(false);
    expect(isAuthPath("/dealers")).toBe(false);
  });

  it("is kept for the account it was remembered for", () => {
    rememberReturnPath({ pathname: "/dealers/test-id", search: "?tab=users", hash: "" }, "staff", staff.id);
    expect(returnPathFor({ role: "dealerUser", id: staff.id })).toBeUndefined();
    expect(returnPathFor({ role: "staff", id: "test-operator-2" })).toBeUndefined();
    expect(destinationFor({ role: "staff", id: "test-operator-2" })).toBe("/dealers");
    expect(returnPathFor(staff)).toBe("/dealers/test-id?tab=users");
    clearReturnPath();
    expect(returnPathFor(staff)).toBeUndefined();
  });

  it("without an account, is kept for any account of the role", () => {
    rememberReturnPath({ pathname: "/dealers/test-id", search: "", hash: "" }, "staff");
    expect(returnPathFor({ role: "staff", id: "test-operator-2" })).toBe("/dealers/test-id");
    expect(returnPathFor({ role: "dealerUser", id: "test-user-1" })).toBeUndefined();
  });

  it("an unsafe location clears the one remembered before", () => {
    rememberReturnPath({ pathname: "/dealers/test-id", search: "", hash: "" }, "staff", staff.id);
    rememberReturnPath({ pathname: "/.//evil.example.com", search: "", hash: "" }, "staff", staff.id);
    expect(returnPathFor(staff)).toBeUndefined();
  });

  describe("rememberGuardedPath (a guard sending a signed-out visitor to sign-in)", () => {
    it("keeps the account of an entry for the same path", () => {
      rememberReturnPath({ pathname: "/dealers", search: "?status=trial", hash: "" }, "staff", staff.id);
      rememberGuardedPath({ pathname: "/dealers", search: "?status=trial", hash: "" }, "staff");
      expect(returnPathFor(staff)).toBe("/dealers?status=trial");
      expect(returnPathFor({ role: "staff", id: "test-operator-2" })).toBeUndefined();
    });

    it("saves an unbound entry for a first visit", () => {
      rememberGuardedPath({ pathname: "/dealers/new", search: "", hash: "" }, "staff");
      expect(returnPathFor({ role: "staff", id: "test-operator-2" })).toBe("/dealers/new");
      expect(returnPathFor({ role: "dealerUser", id: "test-user-1" })).toBeUndefined();
    });

    it("replaces an entry for a different path or role", () => {
      rememberReturnPath({ pathname: "/dealers", search: "", hash: "" }, "staff", staff.id);
      rememberGuardedPath({ pathname: "/dealers/new", search: "", hash: "" }, "staff");
      expect(returnPathFor({ role: "staff", id: "test-operator-2" })).toBe("/dealers/new");
      rememberGuardedPath({ pathname: "/dealers/new", search: "", hash: "" }, "dealerUser");
      expect(returnPathFor({ role: "dealerUser", id: "test-user-1" })).toBe("/dealers/new");
      expect(returnPathFor(staff)).toBeUndefined();
      clearReturnPath();
    });
  });
});

describe("rememberGuardedPath while paused", () => {
  it("keeps an expiry's account-bound entry when a guard redirects from another page", () => {
    rememberReturnPath({ pathname: "/dealers", search: "?view=a", hash: "" }, "staff", "test-operator-a");
    pauseGuardedPaths();
    rememberGuardedPath({ pathname: "/dealers/new", search: "", hash: "" }, "staff");
    expect(returnPathFor({ role: "staff", id: "test-operator-a" })).toBe("/dealers?view=a");
    expect(returnPathFor({ role: "staff", id: "test-operator-b" })).toBeUndefined();
    resumeGuardedPaths();
    clearReturnPath();
  });
});
