import { describe, expect, it } from "vitest";
import { activePerson, deactivatedPerson, invitedPerson, withdrawnPerson } from "../../../test/fixtures/people";
import { groupPeople, invitationLine, matchesText, matchesFilter, sortPeople, type Person } from "./peopleModel";

const person = (row: ReturnType<typeof activePerson>, isYou = false): Person => ({ ...row, isYou });
const now = new Date("2026-12-13T12:00:00Z");

describe("peopleModel", () => {
  it("Sorts_by_name_ignoring_case_and_accents_then_by_address", () => {
    const rows = [
      person(
        activePerson(1, {
          displayName: "casey Example",
          email: "b@example.com",
        }),
      ),
      person(activePerson(2, { displayName: "Avery Example" })),
      person(
        activePerson(3, {
          displayName: "Casey Example",
          email: "a@example.com",
        }),
      ),
      person(activePerson(4, { displayName: "Élise Example" })),
      person(activePerson(5, { displayName: "Blake Example 10" })),
      person(activePerson(6, { displayName: "Blake Example 9" })),
    ];
    expect(sortPeople(rows).map((p) => `${p.displayName} ${p.email}`)).toEqual([
      "Avery Example person2@example.com",
      "Blake Example 9 person6@example.com",
      "Blake Example 10 person5@example.com",
      "Casey Example a@example.com",
      "casey Example b@example.com",
      "Élise Example person4@example.com",
    ]);
  });

  it("Filters_by_name_or_address_ignoring_case_and_surrounding_spaces", () => {
    const dana = person(
      activePerson(1, {
        displayName: "Dana Example",
        email: "dana.example@example.com",
      }),
    );
    expect(matchesFilter(dana, "")).toBe(true);
    expect(matchesFilter(dana, "   ")).toBe(true);
    expect(matchesFilter(dana, " dana ")).toBe(true);
    expect(matchesFilter(dana, "EXAMPLE.COM")).toBe(true);
    expect(matchesFilter(dana, "a e")).toBe(true);
    expect(matchesFilter(dana, "blake")).toBe(false);
  });

  it("Groups_Active_Invited_Deactivated_and_hides_empty_Invited_and_Deactivated", () => {
    const rows = [
      person(deactivatedPerson(1, { displayName: "Zed Example" })),
      person(activePerson(2, { displayName: "Blake Example" })),
      person(invitedPerson(3, { displayName: "Avery Example" })),
      person(activePerson(4, { displayName: "Avery Example" })),
      person(withdrawnPerson(5, { displayName: "Casey Example" })),
    ];
    expect(groupPeople(rows, "").map((g) => [g.state, g.people.map((p) => p.displayName)])).toEqual([
      ["Active", ["Avery Example", "Blake Example"]],
      ["Invited", ["Avery Example"]],
      ["Deactivated", ["Casey Example", "Zed Example"]],
    ]);
    expect(groupPeople([rows[1] as Person], "").map((g) => g.state)).toEqual(["Active"]);
    // With no one at all, Active is still there (empty); the page says so instead.
    expect(groupPeople([], "")).toEqual([{ state: "Active", people: [] }]);
  });

  it("While_filtering_hides_every_group_with_no_match", () => {
    const rows = [person(activePerson(1, { displayName: "Avery Example" })), person(invitedPerson(2, { displayName: "Blake Example" }))];
    expect(groupPeople(rows, "blake").map((g) => g.state)).toEqual(["Invited"]);
    expect(groupPeople(rows, "nobody")).toEqual([]);
  });

  it("Says_how_many_match", () => {
    expect(matchesText(0)).toBe("No one matches");
    expect(matchesText(1)).toBe("1 person matches");
    expect(matchesText(3)).toBe("3 people match");
  });

  it("Invitation_lines", () => {
    // Before its end: the day, as the viewer's local day.
    expect(invitationLine(person(invitedPerson(1, { invitationExpiresAt: "2026-12-20T12:00:00Z" })), now)).toEqual({
      text: "Invitation expires 20 Dec 2026",
      expired: false,
    });
    // At or after its end: expired.
    expect(invitationLine(person(invitedPerson(1, { invitationExpiresAt: "2026-12-13T12:00:00Z" })), now)).toEqual({
      text: "Invitation expired",
      expired: true,
    });
    expect(invitationLine(person(invitedPerson(1, { invitationExpiresAt: "2026-12-01T12:00:00Z" })), now)?.expired).toBe(true);
    // Withdrawn wins, whatever else is sent.
    expect(invitationLine(person(withdrawnPerson(1, { invitationExpiresAt: "2026-12-20T12:00:00Z" })), now)).toEqual({
      text: "Invitation withdrawn",
      expired: false,
    });
    // Nothing for Active and joined-then-deactivated people, or an Invited person without an expiry.
    expect(invitationLine(person(activePerson(1)), now)).toBeUndefined();
    expect(invitationLine(person(deactivatedPerson(1)), now)).toBeUndefined();
    expect(invitationLine(person(invitedPerson(1, { invitationExpiresAt: null })), now)).toBeUndefined();
    expect(invitationLine(person(invitedPerson(1, { invitationExpiresAt: "not a date" })), now)).toBeUndefined();
  });
});
