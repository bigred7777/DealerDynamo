import { describe, expect, it } from "vitest";
import { ApiError, NetworkError, problemType } from "../../api/problem";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "./crmProblems";

describe("crmProblems", () => {
  it("Says_each_refusal_in_plain_words", () => {
    expect(crmErrorMessage(new ApiError(403, "Access denied.", { type: problemType("forbidden") }))).toBe("You no longer have access to this.");
    expect(crmErrorMessage(new ApiError(404, "Not found.", { type: problemType("not-found") }))).toBe(
      "This record is not available. It may belong to a store you cannot see.",
    );
    expect(crmErrorMessage(new ApiError(412, "Someone else changed this record after you opened it."))).toBe(
      "Someone else changed this record after you opened it.",
    );
    expect(crmErrorMessage(new ApiError(503, "Unavailable.", { type: problemType("service-unavailable") }))).toBe(
      "DealerDynamo is busy. Try again in a minute.",
    );
    expect(crmErrorMessage(new ApiError(503, "Something went wrong on our side. Try again in a few minutes."))).toBe(
      "Something went wrong on our side. Try again in a few minutes.",
    );
    expect(crmErrorMessage(new ApiError(400, "The request was refused.", { serverDetail: "rooftopId was bad" }))).toBe("The request was refused.");
    expect(crmErrorMessage(new NetworkError(new Error("offline")))).toBe("The server could not be reached. Check your connection and try again.");
    expect(crmErrorMessage(new Error("Jordan Sample +15550100 secret"))).toBe("Something went wrong. Try again.");
  });

  it("Knows_which_refusals_may_mean_access_changed", () => {
    expect(mayBeAccessChange(new ApiError(403, "x"))).toBe(true);
    expect(mayBeAccessChange(new ApiError(404, "x"))).toBe(true);
    expect(mayBeAccessChange(new ApiError(500, "x"))).toBe(false);
    expect(mayBeAccessChange(new Error("x"))).toBe(false);
  });

  it.each([
    ["no answer", new NetworkError(new Error("offline")), true],
    ["the API's own 500 server-error", new ApiError(500, "x", { type: problemType("server-error") }), true],
    ["a 500 without a body", new ApiError(500, "x"), true],
    ["a 502", new ApiError(502, "x"), true],
    ["a 503 without the API's type", new ApiError(503, "x"), true],
    ["a 504", new ApiError(504, "x"), true],
    ["the API's 503 service-unavailable", new ApiError(503, "x", { type: problemType("service-unavailable") }), false],
    ["a 429", new ApiError(429, "x"), false],
    ["a 409", new ApiError(409, "x", { type: problemType("conflict") }), false],
    ["a 412", new ApiError(412, "x"), false],
  ])("Unclear_outcome_for_%s_is_%s", (_name, error, unclear) => {
    expect(isUnclearOutcome(error)).toBe(unclear);
  });
});
