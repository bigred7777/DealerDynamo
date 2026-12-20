import { describe, expect, it } from "vitest";
import { readApi } from "../../api/client";
import { server } from "../server";
import { appointment, crmStore, crmStoreIds, emptyDay, exampleStore, fakeCrmServer, fullDay, newLead, reply, task } from "./crm";

async function myDay(rooftopId: string | undefined) {
  const { data, response } = await readApi.GET("/api/crm/my-day", { params: { query: { rooftopId: rooftopId as string } } });
  return { data, status: response.status };
}

describe("the CRM fixture", () => {
  it("Answers_My_day_as_the_server_does", async () => {
    const office = crmStore({ rooftopId: crmStoreIds.office, name: "Harbor Office", permissions: ["customer.read"] });
    const fake = fakeCrmServer({ stores: [exampleStore, office], myDay: { [exampleStore.rooftopId.toUpperCase()]: fullDay() } });
    server.use(...fake.handlers);
    expect((await myDay(exampleStore.rooftopId)).data).toEqual(fullDay());
    expect((await myDay("not-a-store")).status).toBe(400);
    // customer.read only at the store, or not a store of the person: 404.
    expect((await myDay(office.rooftopId)).status).toBe(404);
    expect((await myDay(crmStoreIds.bay)).status).toBe(404);
    fake.state.stores = [office];
    expect((await myDay(office.rooftopId)).status).toBe(403);
    expect(fake.myDayReads()).toBe(5);
    expect(fake.myDayReads(exampleStore.rooftopId)).toBe(1);
  });

  it("A_store_without_its_own_day_answers_an_empty_one", async () => {
    server.use(...fakeCrmServer().handlers);
    expect((await myDay(exampleStore.rooftopId)).data).toEqual(emptyDay());
  });

  it("Holds_only_made_up_data", () => {
    const text = JSON.stringify([fullDay({ more: true, manager: true }), newLead(1), reply(1), task(1), appointment(1), exampleStore]);
    // No address or number at all in My day's rows; names are from the made-up list.
    expect(text).not.toMatch(/@(?!example\.com)/);
    expect(text).not.toMatch(/\+1(?!555)\d{3}/);
    for (const name of ["Jordan Sample", "Casey Placeholder", "Riley Example"]) expect(text).toContain(name);
  });
});
