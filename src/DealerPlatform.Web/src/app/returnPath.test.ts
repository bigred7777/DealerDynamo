import { describe, expect, it } from "vitest";
import { clearReturnPath, rememberReturnPath, returnPathFor, safeReturnPath } from "./returnPath";

describe("returnPath", () => {
  it.each([
    ["/dealers", "/dealers"],
    ["/dealers?status=trial#list", "/dealers?status=trial#list"],
    ["/dealers/test-id/users", "/dealers/test-id/users"],
  ])("keeps the in-app path %s", (path, expected) => {
    expect(safeReturnPath(path)).toBe(expected);
  });

  it.each([
    "//evil.example.com/steal",
    "/\\evil.example.com",
    "\\\\evil.example.com",
    "/\t/evil.example.com",
    "https://evil.example.com/",
    "javascript:alert(1)",
    "dealers",
    "",
    "/sign-in",
    "/sign-in/two-factor",
    "/sign-in/recovery?x=1",
    "/account/reset-password",
    "/account/accept-invite",
    "/account/authenticator",
    "/account/forgot-password",
    "/SIGN-IN",
  ])("refuses %j", (path) => {
    expect(safeReturnPath(path)).toBeUndefined();
  });

  it("is kept for the role it was remembered for, and only once remembered", () => {
    rememberReturnPath({ pathname: "/dealers/test-id", search: "?tab=users", hash: "" }, "staff");
    expect(returnPathFor("dealerUser")).toBeUndefined();
    expect(returnPathFor("staff")).toBe("/dealers/test-id?tab=users");
    clearReturnPath();
    expect(returnPathFor("staff")).toBeUndefined();
  });
});
