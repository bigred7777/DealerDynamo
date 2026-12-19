import { describe, expect, it } from "vitest";
import type { components } from "../api/schema";
import { fakeAccountServer, fakeMe } from "./fakeAccount";
import { server } from "./server";

type MeResponse = components["schemas"]["MeResponse"];

async function me(): Promise<MeResponse> {
  const response = await fetch(new URL("/api/me", window.location.origin));
  expect(response.status).toBe(200);
  return (await response.json()) as MeResponse;
}

describe("fakeAccountServer /api/me", () => {
  it("The_default_me_holds_no_permission_and_an_eastern_store", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full" }).handlers);

    const answer = await me();

    // No CRM permission, so chat and administration tests keep their meaning; CRM tests pass their own stores.
    expect(answer.rooftops).toEqual(fakeMe.rooftops);
    expect(answer.rooftops).toHaveLength(1);
    expect(answer.rooftops[0]?.permissions).toEqual([]);
    expect(answer.rooftops[0]?.timeZone).toBe("America/New_York");
  });

  it("Stores_replace_the_rooftops_in_me", async () => {
    const stores: MeResponse["rooftops"] = [
      {
        rooftopId: "00000000-0000-4000-8000-0000000000c2",
        name: "Harbor Motors",
        roles: ["Salesperson"],
        permissions: ["customer.read", "lead.read"],
        timeZone: "America/Los_Angeles",
      },
    ];
    server.use(...fakeAccountServer({ kind: "dealerUser", session: "full", stores }).handlers);

    const answer = await me();

    expect(answer.rooftops).toEqual(stores);
    expect(answer.userId).toBe(fakeMe.userId);
  });
});
