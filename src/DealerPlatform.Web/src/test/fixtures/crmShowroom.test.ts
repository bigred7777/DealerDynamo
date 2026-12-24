import { describe, expect, it } from "vitest";
import { api, readApi } from "../../api/client";
import { server } from "../server";
import { crmStore, crmStoreIds, fakeCrmServer, managerCodes, salespersonCodes, type FakeCrmOptions } from "./crm";
import { queueOf, showroomPeople as p, walkIn } from "./crmShowroom";

/** The up queue's fake answers as the server does (`ShowroomEndpoints`, `UpQueueService`), asked through the app's own client. */
const harbor = crmStoreIds.harbor;
const bay = crmStoreIds.bay;
const manager = crmStore({ rooftopId: harbor, name: "Harbor Motors", permissions: managerCodes });

function start(options: FakeCrmOptions = {}) {
  const fake = fakeCrmServer({ stores: [manager], ...options });
  server.use(...fake.handlers);
  return fake;
}
const at = (rooftop: string) => ({ params: { path: { rooftop } } });
const read = (store = harbor) => readApi.GET("/api/showroom/{rooftop}/up-queue", at(store));
const join = (store = harbor) => api.POST("/api/showroom/{rooftop}/up-queue/join", at(store));
const leave = () => api.POST("/api/showroom/{rooftop}/up-queue/leave", at(harbor));
const away = () => api.POST("/api/showroom/{rooftop}/up-queue/away", at(harbor));
const back = () => api.POST("/api/showroom/{rooftop}/up-queue/back", at(harbor));
const move = (userId: string, direction: "up" | "down", passingUserId: string) =>
  api.POST("/api/showroom/{rooftop}/up-queue/move", { ...at(harbor), body: { userId, direction, passingUserId } });
const remove = (userId: string, store = harbor) => api.DELETE("/api/showroom/{rooftop}/up-queue/{userId}", { params: { path: { rooftop: store, userId } } });

interface Refused {
  error?: unknown;
  response: Response;
}
const refusal = ({ error, response }: Refused) => [response.status, (error as { type?: string } | undefined)?.type?.split("/").at(-1)];
const order = (answer: { data?: { userId: string; position: number; status: string }[] | undefined }) => answer.data?.map((m) => [m.userId, m.position, m.status]);

describe("the showroom fixture", () => {
  it("Reads_the_queue_in_order_and_an_empty_one", async () => {
    const fake = start();
    expect((await read()).data).toEqual([]);
    fake.state.showroom.queues[harbor] = queueOf(p.riley, [p.morgan, "Away"]);
    expect((await read()).data).toEqual([
      { userId: p.riley, displayName: "Riley Example", position: 1, status: "Available", canTakeCustomers: true },
      { userId: p.morgan, displayName: "Morgan Example", position: 2, status: "Away", canTakeCustomers: true },
    ]);
  });

  it("Join_goes_to_the_bottom_and_a_member_is_409", async () => {
    start({ showroom: { queues: { [harbor]: queueOf(p.riley) } } });
    expect(order(await join())).toEqual([[p.riley, 1, "Available"], [p.me, 2, "Available"]]);
    expect(refusal(await join())).toEqual([409, "conflict"]);
  });

  it("Leave_closes_the_gap_and_a_non_member_is_409_on_leave_away_and_back", async () => {
    start({ showroom: { queues: { [harbor]: queueOf(p.riley, p.me, p.morgan) } } });
    expect(order(await leave())).toEqual([[p.riley, 1, "Available"], [p.morgan, 2, "Available"]]);
    for (const change of [leave, away, back]) expect(refusal(await change())).toEqual([409, "conflict"]);
  });

  it("Away_keeps_the_place_and_back_restores_what_the_open_visits_say", async () => {
    const fake = start({ showroom: { queues: { [harbor]: queueOf(p.me, p.riley) } } });
    expect(order(await away())).toEqual([[p.me, 1, "Away"], [p.riley, 2, "Available"]]);
    expect(order(await back())).toEqual([[p.me, 1, "Available"], [p.riley, 2, "Available"]]);
    expect(walkIn(fake.state.showroom, harbor)).toBe(p.me);
    await away();
    expect(order(await back())).toEqual([[p.riley, 1, "Available"], [p.me, 2, "WithCustomer"]]);
    // Leaving and joining again with the customer still here: with a customer too.
    await leave();
    expect(order(await join())?.at(-1)).toEqual([p.me, 2, "WithCustomer"]);
  });

  it("Move_swaps_only_with_the_neighbour_named_and_never_past_an_end", async () => {
    const fake = start({ showroom: { queues: { [harbor]: queueOf(p.me, p.riley, p.morgan) } } });
    const ids = () => fake.state.showroom.queues[harbor]?.map((m) => m.userId);
    expect(order(await move(p.morgan, "up", p.riley))?.map((m) => m[0])).toEqual([p.me, p.morgan, p.riley]);
    expect(order(await move(p.me, "down", p.morgan))?.map((m) => m[0])).toEqual([p.morgan, p.me, p.riley]);
    // Not the neighbour that way, the wrong way round, and past either end.
    for (const stale of [move(p.riley, "up", p.morgan), move(p.me, "up", p.riley), move(p.morgan, "up", p.riley), move(p.riley, "down", p.me)]) {
      expect(refusal(await stale)).toEqual([409, "conflict"]);
    }
    expect(refusal(await move(p.pat, "up", p.riley))).toEqual([404, "not-found"]);
    expect(refusal(await move(p.riley, "sideways" as "up", p.me))).toEqual([400, "validation-failed"]);
    expect(refusal(await api.POST("/api/showroom/{rooftop}/up-queue/move", { ...at(harbor), body: { userId: p.riley, direction: "up" } }))).toEqual([400, "validation-failed"]);
    expect(ids()).toEqual([p.morgan, p.me, p.riley]);
  });

  it("Remove_closes_the_gap_and_a_non_member_is_404", async () => {
    start({ showroom: { queues: { [harbor]: queueOf(p.riley, p.morgan) } } });
    expect(order(await remove(p.riley))).toEqual([[p.morgan, 1, "Available"]]);
    expect(refusal(await remove(p.riley))).toEqual([404, "not-found"]);
  });

  it("A_permission_held_nowhere_is_403_and_a_store_outside_it_is_404", async () => {
    const fake = start({ stores: [crmStore({ rooftopId: harbor, name: "Harbor Motors", permissions: salespersonCodes })] });
    expect(refusal(await remove(p.riley))).toEqual([403, "forbidden"]);
    expect(refusal(await move(p.riley, "up", p.me))).toEqual([403, "forbidden"]);
    expect(refusal(await read(bay))).toEqual([404, "not-found"]);
    // A manager at Harbor who only reads leads at Bay.
    fake.state.stores = [manager, crmStore({ rooftopId: bay, name: "Bay Motors", permissions: ["lead.read"] })];
    expect((await read(bay)).response.status).toBe(200);
    expect(refusal(await remove(p.riley, bay))).toEqual([404, "not-found"]);
    expect(refusal(await join(bay))).toEqual([404, "not-found"]);
    fake.state.stores = [crmStore({ rooftopId: harbor, name: "Harbor Motors", permissions: ["lead.read"] })];
    expect(refusal(await join())).toEqual([403, "forbidden"]);
    fake.state.stores = [crmStore({ rooftopId: harbor, name: "Harbor Motors", permissions: ["customer.read"] })];
    expect(refusal(await read())).toEqual([403, "forbidden"]);
  });

  it("Walk_in_takes_the_first_available_who_can_and_sends_them_to_the_bottom", async () => {
    const fake = start({ showroom: { queues: { [harbor]: queueOf([p.morgan, "Away"], p.avery, p.riley, p.pat) } } });
    const avery = fake.state.showroom.people[p.avery];
    if (avery !== undefined) avery.canTakeCustomers = false;
    expect((await read()).data?.map((m) => m.canTakeCustomers)).toEqual([true, false, true, true]);
    expect(walkIn(fake.state.showroom, harbor)).toBe(p.riley);
    expect(order(await read())).toEqual([[p.morgan, 1, "Away"], [p.avery, 2, "Available"], [p.pat, 3, "Available"], [p.riley, 4, "WithCustomer"]]);
    expect(walkIn(fake.state.showroom, harbor)).toBe(p.pat);
    expect(walkIn(fake.state.showroom, harbor)).toBeUndefined();
  });

  it("A_failure_after_the_commit_has_done_the_work", async () => {
    const fake = start();
    fake.state.showroom.failing = [{ method: "POST", path: "/join", status: 500, slug: "server-error", times: 1, afterCommit: true }];
    expect(refusal(await join())).toEqual([500, "server-error"]);
    expect(order(await read())).toEqual([[p.me, 1, "Available"]]);
  });

  it("State_starts_fresh_for_each_server", async () => {
    const given = { queues: { [harbor]: queueOf(p.riley) } };
    start({ showroom: given });
    await join();
    expect(given.queues[harbor]).toHaveLength(1);
    start();
    expect((await read()).data).toEqual([]);
  });
});
