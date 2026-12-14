import { describe, expect, it } from "vitest";
import { ApiError, NetworkError, problemType, toApiError } from "../../api/problem";
import {
  canMakeAdministrator,
  canResetTwoFactor,
  isPendingAdministrator,
  personStatusWords,
  refusalOf,
  resetTooManyLine,
  type DealerPerson,
} from "./peopleAccessWords";

const person = (overrides: Partial<DealerPerson>): DealerPerson => ({
  userId: "00000000-0000-4000-8000-0000000000a1",
  displayName: "Ava Example",
  state: "Active",
  isAdministrator: false,
  joined: true,
  ...overrides,
});

const refused = (status: number, slug: string, extra: { fieldErrors?: Record<string, string[]> } = {}) =>
  new ApiError(status, `Refused ${slug}.`, { type: problemType(slug), ...extra });

describe("peopleAccessWords", () => {
  it("says each state in words; a withdrawn invitation is a Deactivated person who never joined", () => {
    expect(personStatusWords({ state: "Active", joined: true })).toBe("Active");
    expect(personStatusWords({ state: "Invited", joined: false })).toBe("Invited, not joined yet");
    expect(personStatusWords({ state: "Deactivated", joined: true })).toBe("Deactivated");
    expect(personStatusWords({ state: "Deactivated", joined: false })).toBe("Invitation withdrawn");
  });

  it("offers each action only where the server allows it", () => {
    expect(canMakeAdministrator(person({}))).toBe(true);
    expect(canMakeAdministrator(person({ isAdministrator: true }))).toBe(false);
    expect(canMakeAdministrator(person({ state: "Deactivated" }))).toBe(false);
    expect(canMakeAdministrator(person({ state: "Invited", joined: false }))).toBe(false);
    expect(canResetTwoFactor(person({ state: "Deactivated" }))).toBe(true);
    expect(canResetTwoFactor(person({ state: "Invited", joined: false }))).toBe(false);
    expect(canResetTwoFactor(person({ state: "Deactivated", joined: false }))).toBe(false);
    expect(isPendingAdministrator(person({ state: "Invited", joined: false, isAdministrator: true }))).toBe(true);
    expect(isPendingAdministrator(person({ state: "Invited", joined: false }))).toBe(false);
  });

  it("says when a reset can be tried again", () => {
    expect(resetTooManyLine(undefined)).toMatch(/Try again later\.$/);
    expect(resetTooManyLine(30)).toMatch(/Try again in about a minute\.$/);
    expect(resetTooManyLine(61)).toMatch(/Try again in about 2 minutes\.$/);
  });

  it("sorts each refusal", () => {
    expect(refusalOf("make", refused(401, "unauthenticated"), "Ava Example")).toBeUndefined();
    expect(refusalOf("reset", refused(409, "tenant-closed"), "Ava Example")).toEqual({ kind: "closed" });
    expect(refusalOf("make", refused(409, "person-not-active"), "Ava Example")).toMatchObject({ kind: "stale", notice: { tone: "warn" } });
    // Reset is offered only for someone who has joined: the server refused the account itself, which an engineer must look at.
    expect(refusalOf("reset", refused(409, "person-not-joined"), "Ava Example")).toEqual({
      kind: "stale",
      notice: {
        tone: "warn",
        title: "Ava Example's two-factor could not be reset. Their account needs an engineer to look at it.",
        lines: ["Nothing was changed."],
      },
    });
    expect(refusalOf("reset", refused(404, "not-found"), "Ava Example")).toMatchObject({ kind: "stale" });
    expect(refusalOf("invite", refused(404, "not-found"), "Ava Example")).toEqual({
      kind: "dialog",
      lines: ["The invitation was not sent.", "This dealer no longer exists."],
    });
    expect(refusalOf("invite", refused(409, "person-address-in-use"), "Ava Example")).toMatchObject({
      kind: "fields",
      fields: { email: "Someone at this dealer already has this address." },
    });
    expect(refusalOf("reset", refused(429, "rate-limited"), "Ava Example", 120)).toEqual({
      kind: "dialog",
      lines: ["Nothing was changed.", resetTooManyLine(120)],
    });
    expect(refusalOf("make", refused(503, "service-unavailable"), "Ava Example")).toMatchObject({ kind: "dialog" });
    expect(refusalOf("make", refused(500, "server-error"), "Ava Example")).toMatchObject({ kind: "unconfirmed" });
    expect(refusalOf("make", new NetworkError(new Error("offline")), "Ava Example")).toMatchObject({ kind: "unconfirmed" });
  });

  it("a malformed request (400 validation-failed without an errors map) gets the general words, not a field refusal", () => {
    // As the server answers a body it cannot read: no `errors` member at all.
    const error = toApiError(new Response(null, { status: 400 }), {
      type: problemType("validation-failed"),
      title: "The request is not valid.",
      status: 400,
    });
    expect(error.fieldErrors).toBeUndefined();
    expect(refusalOf("invite", error, "Ava Example")).toEqual({ kind: "dialog", lines: ["The invitation was not sent.", "The request is not valid."] });
    expect(refusalOf("make", error, "Ava Example")).toEqual({ kind: "dialog", lines: ["Nothing was changed.", "The request is not valid."] });
    expect(refusalOf("reset", error, "Ava Example")).toEqual({ kind: "dialog", lines: ["Nothing was changed.", "The request is not valid."] });
  });

  it("shows only the server's known field sentences, and its own words for the reason", () => {
    const outcome = refusalOf(
      "invite",
      refused(400, "validation-failed", {
        fieldErrors: { email: ["Something the server never says."], displayName: ["Enter a name."], reason: ["Required, 1 to 500 characters."] },
      }),
      "Ava Example",
    );
    expect(outcome).toEqual({
      kind: "fields",
      fields: {
        email: "Enter a valid email address, like name@example.com.",
        displayName: "Enter a name.",
        reason: "Enter a reason of 1 to 500 characters.",
      },
      lines: ["The invitation was not sent.", "Correct the fields marked with a problem, then try again."],
    });
  });
});
