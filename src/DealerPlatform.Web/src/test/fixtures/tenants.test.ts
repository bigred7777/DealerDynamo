import { describe, expect, it } from "vitest";
import { testAntiforgeryToken } from "../handlers";
import { server } from "../server";
import { fakeDealer, fakeTenantId, opsPerson, opsResetLimit, opsResetRetryAfterSeconds, tenantDetail } from "./tenants";

const tenantId = fakeTenantId(3);
const sam = opsPerson({ userId: "00000000-0000-4000-8000-0000000000a1", displayName: "Sam Example" });
const ivy = opsPerson({ userId: "00000000-0000-4000-8000-0000000000b2", displayName: "Ivy Example", state: "Invited", joined: false, isAdministrator: true });

function setup(status: "Active" | "Closed" = "Active") {
  const fake = fakeDealer(tenantDetail({ id: tenantId, name: "Harbor Example Motors", status }), { people: [sam, ivy] });
  server.use(...fake.handlers);
  return fake;
}

async function post(path: string, body: unknown) {
  const response = await fetch(new URL(`/ops/tenants/${tenantId}${path}`, globalThis.location.origin), {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-XSRF-TOKEN": testAntiforgeryToken },
    body: JSON.stringify(body),
  });
  const text = await response.text();
  const json: unknown = text === "" ? undefined : JSON.parse(text);
  return { status: response.status, json: json as Record<string, unknown> | undefined, retryAfter: response.headers.get("Retry-After") };
}

describe("fakeDealer people", () => {
  it("lists names only, never the address", async () => {
    setup();
    const response = await fetch(new URL(`/ops/tenants/${tenantId}/people`, globalThis.location.origin));
    const people = (await response.json()) as Record<string, unknown>[];
    expect(people.map((p) => Object.keys(p).sort())).toEqual([
      ["displayName", "isAdministrator", "joined", "state", "userId"],
      ["displayName", "isAdministrator", "joined", "state", "userId"],
    ]);
    expect(people.map((p) => p["displayName"])).toEqual(["Ivy Example", "Sam Example"]);
    expect(JSON.stringify(people)).not.toContain("@");
  });

  it("checks the fields first, then a Closed dealer, then the person, then the write's own rules", async () => {
    const closed = setup("Closed");
    expect((await post(`/people/${sam.userId}/administrator`, { reason: " " })).status).toBe(400);
    expect((await post(`/people/${sam.userId}/administrator`, { reason: "Owner asked" })).json?.["type"]).toMatch(/tenant-closed$/);
    expect((await post(`/people/${fakeTenantId(99)}/two-factor-reset`, { reason: "Owner asked" })).status).toBe(409);
    expect(closed.people().every((p) => !p.isAdministrator || p.userId === ivy.userId)).toBe(true);
  });

  it("makes an administrator once, then says they already are one; refuses a person who is not Active", async () => {
    setup();
    expect((await post(`/people/${sam.userId}/administrator`, { reason: "Owner asked" })).json).toEqual({ noticeSent: true, alreadyAdministrator: false });
    expect((await post(`/people/${sam.userId}/administrator`, { reason: "Owner asked" })).json).toEqual({ noticeSent: false, alreadyAdministrator: true });
    expect((await post(`/people/${ivy.userId}/administrator`, { reason: "Owner asked" })).json?.["type"]).toMatch(/person-not-active$/);
    expect((await post(`/people/${fakeTenantId(99)}/administrator`, { reason: "Owner asked" })).status).toBe(404);
  });

  it("invites with the dealer's rules and refuses an address in use, ignoring case", async () => {
    const fake = setup();
    const bad = await post("/administrators", { email: "nobody", displayName: "", reason: "" });
    expect(bad.status).toBe(400);
    expect(Object.keys(bad.json?.["errors"] ?? {}).sort()).toEqual(["displayName", "email", "reason"]);
    const taken = await post("/administrators", { email: " SAM.EXAMPLE@example.com ", displayName: "Sam Again", reason: "Owner asked" });
    expect(taken.status).toBe(409);
    expect(taken.json?.["type"]).toMatch(/person-address-in-use$/);
    // Staff are never told who has the address (the dealer's own invite answers with personId; this one does not).
    expect(taken.json).not.toHaveProperty("personId");
    const made = await post("/administrators", { email: "gil@example.com", displayName: " Gil Example ", reason: "Owner asked" });
    expect(made.status).toBe(201);
    expect(fake.people().find((p) => p.displayName === "Gil Example")).toMatchObject({ state: "Invited", isAdministrator: true, joined: false });
  });

  it("an invitation checks the address in use before a missing administrator role, as the server does", async () => {
    const fake = setup();
    fake.setNoAdministratorRole(true);
    const taken = await post("/administrators", { email: "sam.example@example.com", displayName: "Sam Again", reason: "Owner asked" });
    expect(taken.status).toBe(409);
    expect(taken.json?.["type"]).toMatch(/person-address-in-use$/);
    const free = await post("/administrators", { email: "gil@example.com", displayName: "Gil Example", reason: "Owner asked" });
    expect(free.status).toBe(409);
    expect(free.json?.["type"]).toMatch(/\/conflict$/);
  });

  it("resets a joined person, refuses one who has not joined before the limit, and counts only resets made", async () => {
    const fake = setup();
    fake.spendResets(opsResetLimit - 1);
    expect((await post(`/people/${ivy.userId}/two-factor-reset`, { reason: "Lost phone" })).json?.["type"]).toMatch(/person-not-joined$/);
    expect((await post(`/people/${sam.userId}/two-factor-reset`, { reason: "Lost phone" })).json).toEqual({ noticeSent: true });
    const over = await post(`/people/${sam.userId}/two-factor-reset`, { reason: "Lost phone" });
    expect(over.status).toBe(429);
    expect(over.retryAfter).toBe(String(opsResetRetryAfterSeconds));
    expect((await post(`/people/${ivy.userId}/two-factor-reset`, { reason: "Lost phone" })).status).toBe(409);
  });
});
