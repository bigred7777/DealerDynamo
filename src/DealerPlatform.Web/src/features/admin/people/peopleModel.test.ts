import { describe, expect, it } from "vitest";
import { activePerson, deactivatedPerson, invitedPerson, withdrawnPerson } from "../../../test/fixtures/people";
import { duplicateNames, groupPeople, invitationLine, matchesText, matchesFilter, shownName, sortPeople, type Person } from "./peopleModel";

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
    // An empty Active group is hidden like the others; with no one at all there is no group (the page says so instead).
    expect(groupPeople([rows[2] as Person, rows[0] as Person], "").map((g) => g.state)).toEqual(["Invited", "Deactivated"]);
    expect(groupPeople([], "")).toEqual([]);
  });

  it("The_same_name_is_ordered_by_address", () => {
    // Exactly the same name: only the address tells them apart (the id would put them the other way round).
    const rows = [
      person(activePerson(1, { displayName: "Sam Example", email: "sam.b@example.com" })),
      person(activePerson(2, { displayName: "Sam Example", email: "sam.a@example.com" })),
    ];
    expect(sortPeople(rows).map((p) => p.email)).toEqual(["sam.a@example.com", "sam.b@example.com"]);
    expect(sortPeople([...rows].reverse()).map((p) => p.email)).toEqual(["sam.a@example.com", "sam.b@example.com"]);
  });

  it("A_blank_name_is_shown_and_sorted_by_its_address", () => {
    const blank = person(activePerson(1, { displayName: "  ", email: "blake.example@example.com" }));
    const rows = [
      person(activePerson(2, { displayName: "Casey Example" })),
      blank,
      person(activePerson(3, { displayName: "Avery Example" })),
    ];
    expect(shownName(blank)).toBe("blake.example@example.com");
    expect(sortPeople(rows).map(shownName)).toEqual(["Avery Example", "blake.example@example.com", "Casey Example"]);
  });

  it("Finds_names_shared_by_more_than_one_person", () => {
    const rows = [
      person(activePerson(1, { displayName: "Sam Example" })),
      person(invitedPerson(2, { displayName: " sam example " })),
      person(activePerson(3, { displayName: "Avery Example" })),
    ];
    expect([...duplicateNames(rows)]).toEqual(["sam example"]);
    expect(duplicateNames(rows.slice(1)).size).toBe(0);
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
