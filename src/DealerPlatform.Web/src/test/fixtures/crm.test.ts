import { describe, expect, it } from "vitest";
import { api, readApi } from "../../api/client";
import { consent, customer360, emailPoint, phonePoint } from "./crmCustomers";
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

  it("Answers_customer_searches_and_profile_changes_as_the_server_does", async () => {
    const fake = fakeCrmServer({
      customers: [
        customer360(1),
        customer360(2, { emails: [emailPoint(2, { address: "casey.placeholder@example.com" })] }),
        customer360(3, { phones: [phonePoint(3, { number: "+15550100077" })] }),
      ],
    });
    server.use(...fake.handlers);
    const search = async (q?: string) => {
      const { data, response } = await readApi.GET("/api/customers", { params: { query: q === undefined ? {} : { q } } });
      return { names: data?.items.map((c) => c.lastName), status: response.status };
    };
    expect((await search()).names).toEqual(["Example", "Placeholder", "Sample"]);
    expect((await search("sam")).names).toEqual(["Sample"]);
    expect((await search(" Casey.Placeholder@Example.com ")).names).toEqual(["Placeholder"]);
    expect((await search("555-010-0077")).names).toEqual(["Example"]);
    // First names are not searched; one letter is refused.
    expect((await search("Jordan")).names).toEqual([]);
    expect((await search("S")).status).toBe(400);

    const id = customer360(1).id;
    const read = await readApi.GET("/api/customers/{id}", { params: { path: { id } } });
    const etag = read.response.headers.get("ETag") ?? "";
    expect(etag).toBe('"AAAAAAAAB9E="');
    expect(read.data?.ssnLast4).toBe("7319");
    // The fixture's own check needs a write: the test client sends it as the app does.
    const patch = (ifMatch: string) => api.PATCH("/api/customers/{id}", { params: { path: { id }, header: { "If-Match": ifMatch } }, body: { lifecycleStage: "Customer" } });
    expect((await patch('"AAAAAAAAB9I="')).response.status).toBe(412);
    const saved = await patch(etag);
    expect(saved.response.status).toBe(204);
    expect(saved.response.headers.get("ETag")).not.toBe(etag);
  });

  it("Keeps_consent_by_number_or_address_for_the_whole_dealership_as_the_server_does", async () => {
    const shared = "+15550100088";
    const fake = fakeCrmServer({
      customers: [
        customer360(1, { phones: [phonePoint(1, { number: shared, consents: [consent("Sms", "OptOut")] })] }),
        customer360(2, { phones: [phonePoint(2, { number: shared })] }),
      ],
    });
    server.use(...fake.handlers);
    const first = customer360(1).id;
    const second = customer360(2).id;
    const textsAt = async (id: string) => (await readApi.GET("/api/customers/{id}", { params: { path: { id } } })).data?.phones.map((p) => p.consents.find((c) => c.channel === "Sms")?.status ?? "none");
    // Another customer given the same number shows its opt-out too.
    expect(await textsAt(second)).toEqual(["OptOut"]);
    // Removed and added again: the opt-out is still there, and an agreement over it is refused.
    const pointId = phonePoint(1).id;
    expect((await api.DELETE("/api/customers/{id}/phones/{pointId}", { params: { path: { id: first, pointId } } })).response.status).toBe(204);
    expect((await api.POST("/api/customers/{id}/phones", { params: { path: { id: first } }, body: { number: "(555) 010-0088", label: "Mobile", isPrimary: true } })).response.status).toBe(201);
    expect(await textsAt(first)).toEqual(["OptOut"]);
    const agree = await api.POST("/api/customers/{id}/consents", { params: { path: { id: first } }, body: { channel: "Sms", contactPoint: shared, status: "OptIn" } });
    expect(agree.response.status).toBe(409);
    // An agreement recorded for one customer's address shows for the other with that address.
    const email = "shared.address@example.com";
    fake.state.customers.customers.push(customer360(3, { emails: [emailPoint(3, { address: email })] }), customer360(4, { emails: [emailPoint(4, { address: email })] }));
    expect((await api.POST("/api/customers/{id}/consents", { params: { path: { id: customer360(3).id } }, body: { channel: "Email", contactPoint: email, status: "OptIn" } })).response.status).toBe(201);
    const fourth = await readApi.GET("/api/customers/{id}", { params: { path: { id: customer360(4).id } } });
    expect(fourth.data?.emails[0]?.consents.map((c) => c.status)).toEqual(["OptIn"]);
  });
});
