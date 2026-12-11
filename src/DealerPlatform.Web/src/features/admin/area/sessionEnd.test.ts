import { describe, expect, it } from "vitest";
import { ApiError, NetworkError } from "../../../api/problem";
import { sessionEndReasonOf, sessionEndReasons } from "./sessionEnd";

describe("sessionEndReasonOf", () => {
  it.each(sessionEndReasons)("Session_end_reason_is_read_from_a_403: %s", (code) => {
    expect(sessionEndReasonOf(new ApiError(403, "Refused", { reasonCode: code }))).toBe(code);
  });

  it.each([
    ["a 409 tenant-closed (starting a session)", new ApiError(409, "Closed", { reasonCode: "tenant-closed" })],
    ["a 403 without a reason code", new ApiError(403, "Refused")],
    ["a 403 with another reason code", new ApiError(403, "Refused", { reasonCode: "account-changed" })],
    ["a network failure", new NetworkError(new Error("offline"))],
    ["something else", "tenant-closed"],
  ])("Session_end_reason_is_absent_for %s", (_, error) => {
    expect(sessionEndReasonOf(error)).toBeUndefined();
  });
});
