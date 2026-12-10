import { describe, expect, it } from "vitest";
import { ifMatch, ifMatchFromRowVersion } from "./etag";

describe("ifMatch", () => {
  it("passes an ETag header value through as it is (already quoted)", () => {
    expect(ifMatch('"AAAAAAAAB9E="')).toEqual({ "If-Match": '"AAAAAAAAB9E="' });
  });
});

describe("ifMatchFromRowVersion", () => {
  it("quotes a raw base64 row version from a response body, as the server's If-Match parser requires", () => {
    expect(ifMatchFromRowVersion("AAAAAAAAB9E=")).toEqual({ "If-Match": '"AAAAAAAAB9E="' });
    expect(ifMatchFromRowVersion("AAAAAAAAB+/9")).toEqual({ "If-Match": '"AAAAAAAAB+/9"' });
  });

  it("refuses a value that is already quoted, empty or not base64", () => {
    expect(() => ifMatchFromRowVersion('"AAAAAAAAB9E="')).toThrow(/raw base64/);
    expect(() => ifMatchFromRowVersion("")).toThrow(/raw base64/);
    expect(() => ifMatchFromRowVersion('W/"AAAA"')).toThrow(/raw base64/);
    expect(() => ifMatchFromRowVersion("not base64!")).toThrow(/raw base64/);
  });
});
