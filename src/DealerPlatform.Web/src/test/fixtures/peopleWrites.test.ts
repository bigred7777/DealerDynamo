import { describe, expect, it } from "vitest";
import { testAntiforgeryToken } from "../handlers";
import { server } from "../server";
import { fakeAdminServer, fakeSessionId, liveSession, type FakeAdminOptions } from "./admin";
import {
  activePerson,
  atStore,
  defaultAdministrator,
  fakePeople,
  fakePersonId,
  invitedPerson,
  roleId,
  withdrawnPerson,
  deactivatedPerson,
} from "./people";
import { fakeRooftopId, fakeServerNow } from "./tenants";

// Fixture-level tests of the fake People writes: the server's order of checks, its answers, state changes and history rows.

const tenantId = "00000000-0000-4000-8000-00000000d001";
const north = fakeRooftopId(1);
const sam = activePerson(2, { displayName: "Sam Example", email: "sam.example@example.com" });
const ivy = invitedPerson(3, { displayName: "Ivy Example", email: "ivy.example@example.com" });
const wren = withdrawnPerson(4, { displayName: "Wren Example", email: "wren.example@example.com" });
const finn = deactivatedPerson(5, { displayName: "Finn Example", email: "finn.example@example.com" });

function withFake(options: Partial<FakeAdminOptions> = {}) {
  const fake = fakeAdminServer({ tenantId, people: fakePeople({ people: [defaultAdministrator, sam, ivy, wren, finn] }), ...options });
  server.use(...fake.handlers);
  return fake;
}

async function send(method: string, path: string, body?: unknown, headers: Record<string, string> = {}) {
  const response = await fetch(new URL(path, globalThis.location.origin), {
    method,
    headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": testAntiforgeryToken, ...headers },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
  });
  const text = await response.text();
  return {
    status: response.status,
    headers: response.headers,
    body: text === "" ? undefined : (JSON.parse(text) as Record<string, unknown>),
  };
}

const invite = (overrides: Record<string, unknown> = {}) => ({
  email: "new.person@example.com",
  displayName: "New Person",
  administrator: false,
  assignments: [{ rooftopId: north, roleIds: [roleId("Salesperson")] }],
  ...overrides,
});
const typeOf = (body: Record<string, unknown> | undefined) => String(body?.["type"]).split("/").at(-1);

describe("fake People writes", () => {
  it("Invite_creates_an_Invited_person_records_it_and_says_whether_the_email_went", async () => {
    const fake = withFake();
    const created = await send("POST", "/api/admin/people", invite({ email: "  New.Person@example.com " }));
    expect(created.status).toBe(201);
    expect(created.body).toMatchObject({
      invitationSent: true,
      person: {
        displayName: "New Person",
        email: "New.Person@example.com",
        state: "Invited",
        isYou: false,
        invitationExpiresAt: "2026-12-17T15:00:00.000Z",
      },
    });
    fake.failNextInvitationEmail();
    const second = await send("POST", "/api/admin/people", invite({ email: "other@example.com", administrator: true, assignments: [] }));
    expect(second.body).toMatchObject({ invitationSent: false, person: { isAdministrator: true, stores: [] } });
    expect(fake.people.people()).toHaveLength(7);
    const history = await send("GET", "/api/admin/history");
    expect(history.body).toMatchObject([
      {
        what: "Person",
        action: "People:Invited",
        entityType: "User",
        person: { personName: "New Person", administrator: true, after: [] },
      },
      { what: "Person", action: "People:Invited", person: { after: [{ rooftopId: north, roles: ["Salesperson"] }], administrator: false } },
    ]);
  });

  it("Invite_refusals_in_the_servers_order", async () => {
    const fake = withFake();
    const bad = await send("POST", "/api/admin/people", invite({ email: "x@[192.0.2.1]", displayName: " ", assignments: [] }));
    expect(bad.status).toBe(400);
    expect(bad.body?.["errors"]).toEqual({
      email: "Enter a valid email address, like name@example.com.",
      displayName: "Enter a name.",
      assignments: "Make the person an administrator or give them at least one role at a store.",
    });
    const taken = await send("POST", "/api/admin/people", invite({ email: " SAM.example@example.com" }));
    expect([taken.status, typeOf(taken.body), taken.body?.["personId"]]).toEqual([409, "person-address-in-use", sam.id]);
    // The hourly limit counts only what passed every other check.
    fake.spendInvitationEmails(20);
    expect((await send("POST", "/api/admin/people", invite({ email: "sam.example@example.com" }))).status).toBe(409);
    const limited = await send("POST", "/api/admin/people", invite());
    expect([limited.status, typeOf(limited.body), limited.headers.get("Retry-After")]).toEqual([429, "rate-limited", "3600"]);
    fake.refuseNextPeopleWrite(503, "service-unavailable", "Another change to your people is in progress.");
    expect((await send("POST", "/api/admin/people", invite({ email: "z@example.com" }))).status).toBe(503);
  });

  it("Refuses_addresses_the_server_refuses_beyond_the_pages_own_rule", async () => {
    // Domains .NET reads as an IP address, and what its address parser refuses: never more permissive than the server.
    const fake = withFake();
    for (const email of [
      "a@1234",
      "a@1.2.3",
      "a@0x7f.1",
      "a@1.2.3.4",
      "a@::1",
      "a..b@example.com",
      ".a@example.com",
      "a.@example.com",
      "a@example..com",
      "a@.example.com",
      "a(b)@example.com",
      "a@exa,mple.com",
    ]) {
      const answer = await send("POST", "/api/admin/people", invite({ email }));
      expect([email, answer.status, answer.body?.["errors"]]).toEqual([
        email,
        400,
        { email: "Enter a valid email address, like name@example.com." },
      ]);
    }
    // Not an IP address to .NET (out of range, or a name): accepted.
    expect((await send("POST", "/api/admin/people", invite({ email: "a@99999999999" }))).status).toBe(201);
    expect((await send("POST", "/api/admin/people", invite({ email: "a@1.2.3.example" }))).status).toBe(201);
    expect(fake.people.people()).toHaveLength(7);
  });

  it("Update_keeps_roles_the_options_do_not_list", async () => {
    const custom = "00000000-0000-4000-8000-0000000ef0ff";
    const kit = activePerson(9, { displayName: "Kit Example", stores: [{ rooftopId: north, roleIds: [roleId("Salesperson"), custom] }] });
    const fake = withFake({ people: fakePeople({ people: [defaultAdministrator, kit] }) });
    const answer = await send("PUT", `/api/admin/people/${kit.id}`, {
      displayName: "Kit Example",
      administrator: false,
      assignments: [{ rooftopId: north, roleIds: [roleId("Office")] }],
    });
    expect(answer.status).toBe(200);
    expect(fake.people.people().find((p) => p.id === kit.id)?.stores).toEqual([{ rooftopId: north, roleIds: [roleId("Office"), custom] }]);
    // Taking every listed role away still keeps the unlisted one.
    await send("PUT", `/api/admin/people/${kit.id}`, { displayName: "Kit Example", administrator: true, assignments: [] });
    expect(fake.people.people().find((p) => p.id === kit.id)?.stores).toEqual([{ rooftopId: north, roleIds: [custom] }]);
  });

  it("Writes_are_refused_under_view_as_and_for_a_non_administrator", async () => {
    const fake = withFake({ caller: "operator", sessions: [liveSession(1)] });
    const refused = await send("POST", "/api/admin/people", invite(), {
      "X-Impersonate-Tenant": tenantId,
      "X-Impersonation-Session": fakeSessionId(1),
    });
    expect(refused.status).toBe(403);
    fake.setCaller("dealerUser");
    expect((await send("POST", `/api/admin/people/${sam.id}/deactivate`)).status).toBe(403);
    expect(fake.people.people()).toHaveLength(5);
  });

  it("Update_changes_name_roles_and_administrator_with_a_row_each", async () => {
    const fake = withFake();
    const answer = await send("PUT", `/api/admin/people/${sam.id}`, {
      displayName: "Samuel Example",
      administrator: true,
      assignments: [{ rooftopId: north, roleIds: [roleId("Sales Manager"), roleId("Salesperson")] }],
    });
    expect(answer.status).toBe(200);
    expect(answer.body).toMatchObject({
      displayName: "Samuel Example",
      isAdministrator: true,
      stores: [atStore(north, "Salesperson", "Sales Manager")],
    });
    const history = await send("GET", "/api/admin/history");
    expect((history.body as unknown as { action: string }[]).map((r) => r.action)).toEqual([
      "People:MadeAdministrator",
      "People:RolesChanged",
      "People:NameChanged",
    ]);
    expect(fake.people.people().find((p) => p.id === sam.id)?.displayName).toBe("Samuel Example");
  });

  it("Guards_and_states", async () => {
    withFake();
    const self = await send("PUT", `/api/admin/people/${defaultAdministrator.id}`, {
      displayName: "Dana Example",
      administrator: false,
      assignments: [{ rooftopId: north, roleIds: [roleId("Office")] }],
    });
    expect([self.status, typeOf(self.body)]).toEqual([409, "cannot-change-yourself"]);
    expect(typeOf((await send("POST", `/api/admin/people/${defaultAdministrator.id}/deactivate`)).body)).toBe("cannot-change-yourself");
    expect(typeOf((await send("POST", `/api/admin/people/${sam.id}/invitation`)).body)).toBe("person-not-invitable");
    expect(typeOf((await send("POST", `/api/admin/people/${wren.id}/reactivate`)).body)).toBe("person-not-joined");
    expect((await send("POST", `/api/admin/people/${fakePersonId(99)}/deactivate`)).status).toBe(404);
    expect((await send("POST", "/api/admin/people/not-an-id/deactivate")).status).toBe(404);
    expect((await send("POST", `/api/admin/people/${finn.id}/reactivate`)).status).toBe(204);
    expect((await send("POST", `/api/admin/people/${finn.id}/reactivate`)).status).toBe(204);
  });

  it("Withdraw_invite_again_send_again_and_a_failed_email", async () => {
    const fake = withFake({ now: () => fakeServerNow });
    expect((await send("POST", `/api/admin/people/${ivy.id}/deactivate`)).status).toBe(204);
    expect(fake.people.people().find((p) => p.id === ivy.id)).toMatchObject({
      state: "Deactivated",
      invitationWithdrawn: true,
      invitationExpiresAt: null,
    });
    fake.failNextInvitationEmail();
    const again = await send("POST", `/api/admin/people/${ivy.id}/invitation`);
    expect([again.status, typeOf(again.body)]).toEqual([502, "invite-email-failed"]);
    // The invitation stands: Invited again with a new link.
    expect(fake.people.people().find((p) => p.id === ivy.id)).toMatchObject({ state: "Invited", invitationWithdrawn: false });
    expect((await send("POST", `/api/admin/people/${ivy.id}/invitation`)).status).toBe(204);
    const history = await send("GET", "/api/admin/history");
    expect((history.body as unknown as { action: string }[]).map((r) => r.action)).toEqual([
      "People:InvitationSent",
      "People:InvitedAgain",
      "People:InvitationWithdrawn",
    ]);
  });
  describe("two-factor reset", () => {
    const reset = (id: string, headers: Record<string, string> = {}) =>
      send("POST", `/api/admin/people/${id}/two-factor-reset`, undefined, headers);

    it("Resets_a_joined_person_records_it_and_says_whether_the_notice_went", async () => {
      const fake = withFake();
      const done = await reset(sam.id);
      expect([done.status, done.body]).toEqual([200, { noticeSent: true }]);
      fake.failNextSecurityNotice();
      // As the server: a person who joined and was then deactivated can be reset too.
      expect((await reset(finn.id)).body).toEqual({ noticeSent: false });
      expect((await reset(sam.id)).body).toEqual({ noticeSent: true });
      expect(fake.twoFactorResets()).toEqual([sam.id, finn.id, sam.id]);
      // Nothing on the list changes.
      expect(fake.people.people().find((p) => p.id === sam.id)).toEqual(sam);
      const history = await send("GET", "/api/admin/history");
      expect((history.body as unknown as { action: string; actor: string; person: unknown }[]).slice(0, 2)).toMatchObject([
        { what: "Person", action: "People:TwoFactorReset", entityType: "User", actor: "Dana Example", person: { personId: sam.id, personName: "Sam Example" } },
        { action: "People:TwoFactorReset", person: { personId: finn.id, personName: "Finn Example" } },
      ]);
    });

    it("Refusals_in_the_servers_order_and_only_a_reset_that_passes_every_check_counts", async () => {
      const fake = withFake();
      // The lock or the caller re-check come first, before the person is looked up.
      fake.refuseNextPeopleWrite(403, "forbidden", "You are no longer an administrator of this dealership.");
      expect((await reset(fakePersonId(99))).status).toBe(403);
      fake.refuseNextPeopleWrite(503, "service-unavailable", "Another change to your people is in progress.");
      expect((await reset(defaultAdministrator.id)).status).toBe(503);
      expect((await reset(fakePersonId(99))).status).toBe(404);
      expect((await reset("not-an-id")).status).toBe(404);
      const self = await reset(defaultAdministrator.id);
      expect([self.status, typeOf(self.body), self.body?.["detail"]]).toEqual([
        409,
        "cannot-change-yourself",
        "You cannot reset your own two-factor. Another administrator or DealerDynamo support can do it.",
      ]);
      expect([(await reset(ivy.id)).status, typeOf((await reset(wren.id)).body)]).toEqual([409, "person-not-joined"]);
      expect(typeOf((await reset(ivy.id)).body)).toBe("person-not-joined");
      // None of those used the limit; the invitation limit is another window.
      fake.spendInvitationEmails(20);
      fake.spendTwoFactorResets(9);
      expect((await reset(sam.id)).status).toBe(200);
      const limited = await reset(sam.id);
      expect([limited.status, typeOf(limited.body), limited.headers.get("Retry-After")]).toEqual([429, "rate-limited", "3600"]);
      // Over the limit, the checks before it still answer first.
      expect(typeOf((await reset(wren.id)).body)).toBe("person-not-joined");
      expect(fake.twoFactorResets()).toEqual([sam.id]);
    });

    it("Is_refused_under_view_as_and_for_a_non_administrator", async () => {
      const fake = withFake({ caller: "operator", sessions: [liveSession(1)] });
      const viewing = await reset(sam.id, { "X-Impersonate-Tenant": tenantId, "X-Impersonation-Session": fakeSessionId(1) });
      expect(viewing.status).toBe(403);
      fake.setCaller("dealerUser");
      expect((await reset(sam.id)).status).toBe(403);
      expect(fake.twoFactorResets()).toEqual([]);
    });
  });
});
