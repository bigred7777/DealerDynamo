import { describe, expect, it } from "vitest";
import { server } from "../server";
import { fakeAdminServer, fakeSessionId, liveSession, type FakeAdminOptions } from "./admin";
import {
  activePerson,
  atStore,
  deactivatedPerson,
  defaultAdministrator,
  fakePeople,
  fakePersonId,
  invitedPerson,
  peopleRoles,
  withdrawnPerson,
} from "./people";
import { fakeRooftopId } from "./tenants";

// Fixture-level tests of the fake People reads: the server's shapes, `isYou` by caller, and the pipeline's refusals. Requests are made
// with fetch directly.

const tenantId = "00000000-0000-4000-8000-00000000d001";
const viewAs = {
  "X-Impersonate-Tenant": tenantId,
  "X-Impersonation-Session": fakeSessionId(1),
};

function withFake(options: Partial<FakeAdminOptions> = {}) {
  const fake = fakeAdminServer({ tenantId, ...options });
  server.use(...fake.handlers);
  return fake;
}

async function get(path: string, headers: Record<string, string> = {}): Promise<{ status: number; body: unknown }> {
  const response = await fetch(new URL(path, globalThis.location.origin), {
    headers,
  });
  const text = await response.text();
  return {
    status: response.status,
    body: text === "" ? undefined : (JSON.parse(text) as unknown),
  };
}

describe("fakePeople", () => {
  it("Builders_make_the_server_shapes_for_each_state", () => {
    expect(activePerson(2)).toEqual({
      id: fakePersonId(2),
      displayName: "Example Person 2",
      email: "person2@example.com",
      state: "Active",
      isAdministrator: false,
      invitationExpiresAt: null,
      invitationWithdrawn: false,
      stores: [{ rooftopId: fakeRooftopId(1), roleIds: [peopleRoles[0]?.id] }],
    });
    // An invitation lasts seven days; a withdrawn one is Deactivated with no expiry.
    expect(invitedPerson(3)).toMatchObject({
      state: "Invited",
      invitationExpiresAt: "2026-12-17T15:00:00.000Z",
      invitationWithdrawn: false,
    });
    expect(withdrawnPerson(4)).toMatchObject({
      state: "Deactivated",
      invitationExpiresAt: null,
      invitationWithdrawn: true,
    });
    expect(deactivatedPerson(5)).toMatchObject({
      state: "Deactivated",
      invitationExpiresAt: null,
      invitationWithdrawn: false,
    });
    expect(defaultAdministrator).toMatchObject({
      displayName: "Dana Example",
      email: "dana.example@example.com",
      isAdministrator: true,
      stores: [],
    });
    expect(new Set([1, 2, 3, 300].map(fakePersonId)).size).toBe(4);
  });

  it("Lists_nine_roles_without_Group_Admin_and_finds_them_by_name", () => {
    expect(peopleRoles.map((r) => r.name)).toEqual([
      "Salesperson",
      "BDC Agent",
      "Sales Manager",
      "F&I Manager",
      "Service Advisor",
      "Technician",
      "Parts Counter",
      "Office",
      "General Manager",
    ]);
    expect(new Set(peopleRoles.map((r) => r.id)).size).toBe(9);
    expect(peopleRoles.every((r) => r.description.endsWith("."))).toBe(true);
    expect(atStore(fakeRooftopId(2), "Office", "Technician").roleIds).toEqual([peopleRoles[7]?.id, peopleRoles[5]?.id]);
    expect(() => atStore(fakeRooftopId(2), "Group Admin")).toThrow();
  });

  it("Mutators_change_what_is_answered", () => {
    const people = fakePeople({ people: [activePerson(1), activePerson(2)] });
    people.updatePerson(fakePersonId(2), { displayName: "Renamed Example" });
    expect(people.people().map((p) => p.displayName)).toEqual(["Example Person 1", "Renamed Example"]);
    people.setPeople([invitedPerson(3)]);
    expect(people.list(true).map((p) => p.id)).toEqual([fakePersonId(3)]);
    expect(() => {
      people.updatePerson(fakePersonId(9), { displayName: "Nobody" });
    }).toThrow();
  });
});

describe("fakeAdminServer: People reads", () => {
  it("By_default_answers_one_administrator_who_is_you", async () => {
    withFake();
    const answer = await get("/api/admin/people");
    expect(answer.status).toBe(200);
    expect(answer.body).toEqual([{ ...defaultAdministrator, isYou: true }]);
  });

  it("Answers_in_the_stored_order_with_isYou_for_youId_only", async () => {
    const people = fakePeople({
      people: [activePerson(3), activePerson(2), invitedPerson(4)],
      youId: fakePersonId(2),
    });
    withFake({ people });
    const answer = await get("/api/admin/people");
    expect((answer.body as { id: string; isYou: boolean }[]).map((p) => [p.id, p.isYou])).toEqual([
      [fakePersonId(3), false],
      [fakePersonId(2), true],
      [fakePersonId(4), false],
    ]);
  });

  it("Staff_viewing_as_the_dealer_read_with_a_session_and_are_nobody_on_the_list", async () => {
    const fake = withFake({ caller: "operator", sessions: [liveSession(1)] });
    const answer = await get("/api/admin/people", viewAs);
    expect(answer.status).toBe(200);
    expect(answer.body).toEqual([{ ...defaultAdministrator, isYou: false }]);
    expect(fake.impersonatedRequests().map((r) => `${r.method} ${r.path}`)).toEqual(["GET /api/admin/people"]);
    // Without a session the admin reads are refused, as on the server.
    expect((await get("/api/admin/people", { "X-Impersonate-Tenant": tenantId })).status).toBe(403);
  });

  it("A_dealership_user_who_is_not_an_administrator_is_refused", async () => {
    withFake({ caller: "dealerUser" });
    expect((await get("/api/admin/people")).status).toBe(403);
    expect((await get("/api/admin/people/options")).status).toBe(403);
  });

  it("Options_list_every_store_by_name_and_the_nine_roles", async () => {
    const north = { rooftopId: fakeRooftopId(2), name: "Example North Store" };
    const east = { rooftopId: fakeRooftopId(1), name: "Example East Store" };
    withFake({ rooftops: [north, east] });
    const answer = await get("/api/admin/people/options");
    expect(answer.status).toBe(200);
    expect(answer.body).toEqual({
      stores: [
        { id: east.rooftopId, name: east.name },
        { id: north.rooftopId, name: north.name },
      ],
      roles: peopleRoles,
    });
  });
});
