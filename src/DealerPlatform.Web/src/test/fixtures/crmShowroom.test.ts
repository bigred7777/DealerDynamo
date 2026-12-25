import { describe, expect, it } from "vitest";
import { api, readApi } from "../../api/client";
import type { components } from "../../api/schema";
import { server } from "../server";
import { crmStore, crmStoreIds, fakeCrmServer, managerCodes, salespersonCodes, type FakeCrmOptions } from "./crm";
import { customer360, emailPoint } from "./crmCustomers";
import { maxOpenVisits, queueOf, showroomPeople as p, visitOf, walkIn } from "./crmShowroom";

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

  const open = (store = harbor) => readApi.GET("/api/showroom/{rooftop}/open-visits", at(store));
  const board = (date?: string, store = harbor) =>
    readApi.GET("/api/showroom/{rooftop}/board", { params: { path: { rooftop: store }, ...(date === undefined ? {} : { query: { date } }) } });
  const end = (id: string, outcome: string) => api.POST("/api/showroom/visits/{id}/depart", { params: { path: { id } }, body: { outcome } });
  const ids = (visits: { id: string }[] | undefined) => visits?.map((v) => v.id);
  const [one, two, three] = [visitOf(1), visitOf(2), visitOf(3)];
  const statusOf = (fake: ReturnType<typeof start>, userId: string) => fake.state.showroom.queues[harbor]?.find((m) => m.userId === userId)?.status;

  it("Open_visits_are_of_any_day_and_oldest_first_without_the_ended", async () => {
    const yesterday = visitOf(4, { arrivedAt: "2026-12-17T20:00:00Z" });
    const later = visitOf(5, { arrivedAt: "2026-12-18T14:50:00Z" });
    start({ showroom: { visits: { [harbor]: [later, one, visitOf(6, { departedAt: "2026-12-18T14:59:00Z", outcome: "Sold" }), yesterday], [bay]: [two] } } });
    const { data } = await open();
    expect(ids(data?.visits)).toEqual([yesterday.id, one.id, later.id]);
    expect(data?.more).toBe(false);
  });

  it("Open_visits_past_the_cap_leave_out_the_oldest", async () => {
    const many = Array.from({ length: maxOpenVisits + 1 }, (_, i) => visitOf(i + 1, { arrivedAt: new Date(Date.UTC(2026, 11, 18, 10, i)).toISOString() }));
    start({ showroom: { visits: { [harbor]: many } } });
    const { data } = await open();
    expect(data?.more).toBe(true);
    expect(ids(data?.visits)).toEqual(ids(many.slice(1)));
  });

  it("The_board_is_by_the_day_of_arrival_on_the_store_s_clock_newest_first", async () => {
    // 11:50 PM on the 17th in New York, left after midnight; and 12:05 AM on the 18th.
    const late = visitOf(7, { arrivedAt: "2026-12-18T04:50:00Z", departedAt: "2026-12-18T05:10:00Z", outcome: "Sold" });
    const early = visitOf(8, { arrivedAt: "2026-12-18T05:05:00Z" });
    const fake = start({ showroom: { visits: { [harbor]: [late, early, one] } } });
    expect(ids((await board("2026-12-17")).data)).toEqual([late.id]);
    expect(ids((await board("2026-12-18")).data)).toEqual([one.id, early.id]);
    expect(ids((await board()).data)).toEqual([one.id, early.id]);
    fake.state.showroom.clock = "2026-12-19T06:00:00Z";
    expect((await board()).data).toEqual([]);
  });

  it("The_board_refuses_a_bad_day_and_a_store_with_no_known_time_zone", async () => {
    const fake = start();
    for (const day of ["18 Dec", "2026-02-30", "0202-12-18"]) expect(refusal(await board(day))).toEqual([400, "validation-failed"]);
    for (const timeZone of ["", "Nowhere/Known"]) {
      fake.state.stores = [{ ...manager, timeZone }];
      expect(refusal(await board("2026-12-18"))).toEqual([409, "no-time-zone"]);
      expect((await open()).response.status).toBe(200);
    }
  });

  it("Ending_a_visit_needs_an_outcome_of_1_to_200_characters_and_happens_once", async () => {
    const fake = start({ showroom: { visits: { [harbor]: [one] } } });
    for (const outcome of ["", "   ", "x".repeat(201)]) expect(refusal(await end(one.id, outcome))).toEqual([400, "validation-failed"]);
    expect((await end(one.id, "  Sold ")).data).toEqual({ visitId: one.id });
    expect(fake.state.showroom.visits[harbor]).toEqual([{ ...one, departedAt: "2026-12-18T15:00:00Z", outcome: "Sold" }]);
    expect(refusal(await end(one.id, "Will come back"))).toEqual([409, "visit-already-ended"]);
    expect(fake.state.showroom.visits[harbor]?.[0]?.outcome).toBe("Sold");
    expect(refusal(await end(two.id, "Sold"))).toEqual([404, "not-found"]);
  });

  it("A_visit_never_ends_before_it_began", async () => {
    const fake = start({ showroom: { visits: { [harbor]: [one] }, clock: "2026-12-18T14:00:00Z" } });
    await end(one.id, "Sold");
    expect(fake.state.showroom.visits[harbor]?.[0]?.departedAt).toBe(one.arrivedAt);
  });

  it("Ending_frees_a_salesperson_with_a_customer_only_after_their_last_visit_and_keeps_their_place", async () => {
    const fake = start({ showroom: { queues: { [harbor]: queueOf([p.riley, "WithCustomer"], p.morgan) }, visits: { [harbor]: [one, two] } } });
    await end(one.id, "Sold");
    expect(statusOf(fake, p.riley)).toBe("WithCustomer");
    await end(two.id, "Sold");
    expect(fake.state.showroom.queues[harbor]).toEqual(queueOf(p.riley, p.morgan));
  });

  it("Ending_leaves_someone_away_or_not_in_the_queue_alone", async () => {
    const theirs = { salespersonId: p.morgan };
    const fake = start({ showroom: { queues: { [harbor]: queueOf([p.riley, "Away"]) }, visits: { [harbor]: [one, { ...three, ...theirs }] } } });
    await end(one.id, "Sold");
    await end(three.id, "Sold");
    expect(fake.state.showroom.queues[harbor]).toEqual(queueOf([p.riley, "Away"]));
  });

  it("Visits_follow_the_permission_and_the_store_too", async () => {
    const fake = start({ showroom: { visits: { [bay]: [two] } } });
    expect(refusal(await open(bay))).toEqual([404, "not-found"]);
    expect(refusal(await board("2026-12-18", bay))).toEqual([404, "not-found"]);
    expect(refusal(await end(two.id, "Sold"))).toEqual([404, "not-found"]);
    fake.state.stores = [{ ...manager, permissions: ["customer.read"] }];
    for (const answer of [await open(), await board(), await end(two.id, "Sold")]) expect(refusal(answer)).toEqual([403, "forbidden"]);
  });
});

describe("the showroom fixture: logging a walk-in", () => {
  type Start = components["schemas"]["ShowroomStartVisitRequest"];
  type Typed = components["schemas"]["ShowroomNewCustomerRequest"];
  const log = (body: Partial<Start>) => api.POST("/api/showroom/visits", { body: { rooftopId: harbor, upType: "Fresh", newCustomer: null, ...body } });
  const typed = (over: Typed = {}) => ({ newCustomer: { firstName: "Alex", lastName: "Fictional", phone: null, email: null, ...over } });
  const jordan = customer360(1); // customer1@example.com, +15550100001
  const casey = customer360(2);
  const errors = ({ error }: { error?: unknown }) => Object.keys((error as { errors?: object } | undefined)?.errors ?? {});
  const startWith = (options: FakeCrmOptions = {}) => start({ customers: [jordan, casey], ...options, showroom: { queues: { [harbor]: queueOf([p.riley, "Away"], p.morgan, p.me) }, ...options.showroom } });
  const queue = (fake: ReturnType<typeof start>) => fake.state.showroom.queues[harbor]?.map((m) => [m.userId, m.status]);

  it("Nobody_named_the_first_who_can_take_customers_goes_to_the_bottom", async () => {
    const fake = startWith();
    const answer = await log({ customerId: jordan.id });
    expect(answer.response.status).toBe(201);
    expect(answer.data).toMatchObject({ customerId: jordan.id, salespersonId: p.morgan, customerCreated: false });
    expect(queue(fake)).toEqual([[p.riley, "Away"], [p.me, "Available"], [p.morgan, "WithCustomer"]]);
    expect(fake.state.showroom.visits[harbor]).toMatchObject([{ id: answer.data?.visitId, customerName: "Jordan Sample", salespersonName: "Morgan Example", departedAt: null }]);
    expect((await log({ customerId: casey.id })).response.status).toBe(201);
    // Now nobody: refused, and nothing is written.
    const before = structuredClone(fake.state.showroom);
    const customers = fake.state.customers.customers.length;
    expect(refusal(await log(typed()))).toEqual([409, "no-salesperson-available"]);
    expect(fake.state.showroom).toEqual(before);
    expect(fake.state.customers.customers).toHaveLength(customers);
  });

  it("A_named_person_need_not_be_in_the_queue_but_must_be_able_to_take_customers", async () => {
    const fake = startWith();
    expect((await log({ customerId: jordan.id, salespersonId: p.avery })).data?.salespersonId).toBe(p.avery);
    expect(queue(fake)).toEqual([[p.riley, "Away"], [p.morgan, "Available"], [p.me, "Available"]]);
    // In the queue, whatever their status: with a customer, at the bottom.
    await log({ customerId: casey.id, salespersonId: p.riley });
    expect(queue(fake)).toEqual([[p.morgan, "Available"], [p.me, "Available"], [p.riley, "WithCustomer"]]);
    const avery = fake.state.showroom.people[p.avery];
    if (avery !== undefined) avery.canTakeCustomers = false;
    const refused = await log({ customerId: "00000000-0000-4000-8000-00000000dead", salespersonId: p.avery });
    expect(refusal(refused)).toEqual([400, "validation-failed"]);
    expect(errors(refused)).toEqual(["salespersonId", "customerId"]);
  });

  it("A_refused_body_is_answered_as_the_server_writes_it", async () => {
    startWith();
    expect((await log({ upType: null, ...typed() })).error).toMatchObject({
      status: 400,
      title: "The request is not valid.",
      detail: "One or more fields are invalid.",
      errors: { upType: "Must be one of Fresh, BeBack, Appointment." },
    });
  });

  it("Shapes_are_checked_first_and_together", async () => {
    startWith();
    expect(errors(await log({ rooftopId: null, upType: null }))).toEqual(["rooftopId"]);
    expect(errors(await log({ upType: null }))).toEqual(["upType", "customerId"]);
    expect(errors(await log({ customerId: jordan.id, ...typed() }))).toEqual(["customerId"]);
    expect(errors(await log(typed({ firstName: " ", lastName: null, phone: "12", email: "nobody" })))).toEqual(["newCustomer.lastName", "newCustomer.phone", "newCustomer.email"]);
    expect(errors(await log(typed({ firstName: "x".repeat(101), lastName: "x".repeat(101) })))).toEqual(["newCustomer.firstName", "newCustomer.lastName"]);
    expect(errors(await log({ ...typed(), opportunityId: jordan.id }))).toEqual(["opportunityId"]);
  });

  it("The_store_s_permission_decides_403_and_404", async () => {
    startWith({ stores: [manager, crmStore({ rooftopId: bay, name: "Bay Motors", permissions: ["lead.read"] })] });
    expect(refusal(await log({ rooftopId: bay, customerId: jordan.id }))).toEqual([404, "not-found"]);
    startWith({ stores: [crmStore({ rooftopId: harbor, name: "Harbor Motors", permissions: ["lead.read"] })] });
    expect(refusal(await log({ customerId: jordan.id }))).toEqual([403, "forbidden"]);
  });

  it("Matching_email_first_then_phone_with_last_name", async () => {
    const fake = startWith();
    const every = { salespersonId: p.morgan };
    const who = async (over: Typed) => {
      const { data } = await log({ ...every, ...typed(over) });
      fake.state.showroom.visits[harbor] = [];
      return [data?.customerId, data?.customerCreated];
    };
    // The email decides, whatever the name and the phone say; the match gets the new phone.
    expect(await who({ email: " Customer1@Example.com ", phone: "555-010-0002", lastName: "Placeholder" })).toEqual([jordan.id, false]);
    expect(fake.state.customers.customers.find((c) => c.id === jordan.id)?.phones.map((x) => [x.number, x.isPrimary])).toEqual([["+15550100001", true], ["+15550100002", false]]);
    expect(await who({ phone: "(555) 010-0001", lastName: "SAMPLE" })).toEqual([jordan.id, false]);
    // A phone alone, or with another last name, is nobody.
    expect((await who({ phone: "(555) 010-0001", lastName: null }))[1]).toBe(true);
    expect((await who({ phone: "(555) 010-0001", lastName: "Other" }))[1]).toBe(true);
    expect(fake.state.customers.customers.at(-1)).toMatchObject({ possibleDuplicate: false, source: "Showroom" });
  });

  it("Several_with_one_email_are_told_apart_by_phone_and_last_name_or_make_a_possible_duplicate", async () => {
    const twin = customer360(3, { emails: [emailPoint(1)] });
    const fake = startWith({ customers: [jordan, twin] });
    const shared = { email: "customer1@example.com" };
    expect((await log({ salespersonId: p.morgan, ...typed({ ...shared, phone: "555-010-0003", lastName: "Example" }) })).data).toMatchObject({ customerId: twin.id, customerCreated: false });
    expect((await log({ salespersonId: p.morgan, ...typed(shared) })).data?.customerCreated).toBe(true);
    expect(fake.state.customers.customers.at(-1)).toMatchObject({ firstName: "Alex", possibleDuplicate: true });
  });

  // CRM return visits design 4.1 to 4.3.
  const key = "00000000-0000-4000-8000-0000000000aa";
  const visits = (fake: ReturnType<typeof start>) => fake.state.showroom.visits[harbor] ?? [];
  const openOf = (over: Partial<ReturnType<typeof visitOf>> = {}) => visitOf(1, { customerId: jordan.id, customerName: "Jordan Sample", ...over });

  it("Start_twice_with_one_key_is_one_visit_and_the_same_answer", async () => {
    const fake = startWith();
    const first = await log({ customerId: jordan.id, clientKey: key });
    expect(first.data).toMatchObject({ replayed: false, endedEarlierVisitId: null });
    const before = structuredClone(fake.state.showroom);
    expect(await log({ customerId: jordan.id, clientKey: key.toUpperCase() })).toMatchObject({ response: { status: 201 }, data: { ...first.data, replayed: true } });
    expect(fake.state.showroom).toEqual(before);
    // Also once the visit has ended.
    await api.POST("/api/showroom/visits/{id}/depart", { params: { path: { id: first.data?.visitId ?? "" } }, body: { outcome: "Sold" } });
    expect((await log({ customerId: jordan.id, clientKey: key })).data).toMatchObject({ visitId: first.data?.visitId, replayed: true });
    expect(visits(fake)).toHaveLength(1);
  });

  it("A_key_of_another_customer_or_store_is_409_conflict_and_all_zeros_400", async () => {
    const fake = startWith({ stores: [manager, crmStore({ rooftopId: bay, name: "Bay Motors", permissions: managerCodes })] });
    await log({ customerId: jordan.id, clientKey: key });
    expect(refusal(await log({ customerId: casey.id, clientKey: key }))).toEqual([409, "conflict"]);
    expect(refusal(await log({ rooftopId: bay, customerId: jordan.id, clientKey: key, salespersonId: p.morgan }))).toEqual([409, "conflict"]);
    expect(errors(await log({ customerId: casey.id, clientKey: "00000000-0000-0000-0000-000000000000" }))).toEqual(["clientKey"]);
    expect(visits(fake)).toHaveLength(1);
  });

  it("An_open_visit_from_today_refuses_with_its_ids_and_keeps_nothing", async () => {
    const fake = startWith();
    fake.state.showroom.visits[harbor] = [openOf()];
    const before = structuredClone(fake.state);
    // Chosen, or typed and matched by the email: the typed phone is not kept. Before "nobody available".
    fake.state.showroom.queues[harbor] = before.showroom.queues[harbor] = [];
    for (const who of [{ customerId: jordan.id }, typed({ email: "customer1@example.com", phone: "555-010-0077" })]) {
      const refused = await log(who);
      expect(refusal(refused)).toEqual([409, "customer-already-in-showroom"]);
      expect(refused.error).toMatchObject({ visitId: openOf().id, arrivedAt: "2026-12-18T14:25:00Z", salespersonId: p.riley });
    }
    expect(fake.state).toEqual(before);
  });

  it("An_open_visit_from_an_earlier_store_day_is_ended_and_the_new_one_recorded", async () => {
    // 11:59 PM on the 17th in New York; its salesperson is free again, and so is next up.
    const fake = startWith({ showroom: { visits: { [harbor]: [openOf({ arrivedAt: "2026-12-18T04:59:00Z" })] }, queues: { [harbor]: queueOf([p.riley, "WithCustomer"], p.morgan) } } });
    const { data } = await log({ customerId: jordan.id });
    expect(data).toMatchObject({ salespersonId: p.riley, replayed: false, endedEarlierVisitId: openOf().id });
    expect(visits(fake)).toMatchObject([{ id: openOf().id, departedAt: "2026-12-18T15:00:00Z", outcome: "Ended when the customer came back." }, { id: data?.visitId, departedAt: null }]);
    expect(queue(fake)).toEqual([[p.morgan, "Available"], [p.riley, "WithCustomer"]]);
  });

  it("An_earlier_visit_stays_open_when_nobody_can_take_the_customer", async () => {
    const fake = startWith();
    fake.state.showroom.visits[harbor] = [openOf({ arrivedAt: "2026-12-17T15:00:00Z" })];
    fake.state.showroom.queues[harbor] = [];
    expect(refusal(await log({ customerId: jordan.id }))).toEqual([409, "no-salesperson-available"]);
    expect(visits(fake)).toMatchObject([{ departedAt: null }]);
  });

  it("A_store_with_no_time_zone_refuses_for_an_open_visit_of_any_day", async () => {
    startWith({ stores: [{ ...manager, timeZone: "" }], showroom: { visits: { [harbor]: [openOf({ arrivedAt: "2026-12-10T15:00:00Z" })] } } });
    expect(refusal(await log({ customerId: jordan.id }))).toEqual([409, "customer-already-in-showroom"]);
  });
});

// CRM return visits design 4.4 and 4.5.
describe("the showroom fixture: calling and handing over", () => {
  const visit = visitOf(1);
  const path = (id = visit.id) => ({ params: { path: { id } } });
  const call = (id?: string) => api.POST("/api/showroom/visits/{id}/call", path(id));
  const handOver = (to: "next" | "me", expectedSalespersonId: string | null = p.riley) => api.POST("/api/showroom/visits/{id}/handover", { ...path(), body: { to, expectedSalespersonId } });
  const startWith = (over: Partial<typeof visit> = {}, queue = queueOf([p.riley, "WithCustomer"], p.morgan, p.me), options: FakeCrmOptions = {}) =>
    start({ ...options, showroom: { visits: { [harbor]: [{ ...visit, ...over }] }, queues: { [harbor]: queue } } });
  const queue = (fake: ReturnType<typeof start>) => fake.state.showroom.queues[harbor]?.map((m) => [m.userId, m.status]);
  const holder = (fake: ReturnType<typeof start>) => fake.state.showroom.visits[harbor]?.[0]?.salespersonId;

  it("Call_twice_within_a_minute_sends_once", async () => {
    const fake = startWith();
    expect((await call()).data).toEqual({ called: true });
    fake.state.showroom.clock = "2026-12-18T15:00:59Z";
    expect((await call()).data).toEqual({ called: false });
    fake.state.showroom.clock = "2026-12-18T15:01:00Z";
    expect((await call()).data).toEqual({ called: true });
    expect(fake.state.showroom.calls.map((c) => c.salespersonId)).toEqual([p.riley, p.riley]);
  });

  it("A_call_after_a_handover_is_sent_to_the_new_salesperson", async () => {
    const fake = startWith();
    expect((await call()).data).toEqual({ called: true });
    expect((await handOver("next")).data).toEqual({ salespersonId: p.morgan });
    expect((await call()).data).toEqual({ called: true });
    expect((await call()).data).toEqual({ called: false });
    expect(fake.state.showroom.calls.map((c) => c.salespersonId)).toEqual([p.riley, p.morgan]);
  });

  it("A_call_with_no_salesperson_or_by_the_visit_s_own_is_not_sent_and_an_ended_visit_is_409", async () => {
    startWith({ salespersonId: null, salespersonName: null });
    expect((await call()).data).toEqual({ called: false });
    startWith({ salespersonId: p.me });
    expect((await call()).data).toEqual({ called: false });
    startWith({ departedAt: "2026-12-18T14:50:00Z", outcome: "Sold" });
    expect(refusal(await call())).toEqual([409, "visit-already-ended"]);
  });

  it("Next_takes_the_turn_and_frees_the_earlier_salesperson", async () => {
    const fake = startWith();
    expect((await handOver("next")).data).toEqual({ salespersonId: p.morgan });
    expect(queue(fake)).toEqual([[p.riley, "Available"], [p.me, "Available"], [p.morgan, "WithCustomer"]]);
    expect(fake.state.showroom.visits[harbor]).toMatchObject([{ salespersonId: p.morgan, salespersonName: "Morgan Example" }]);
    // Sent twice, or by somebody who saw another salesperson: nothing changes.
    expect(refusal(await handOver("next"))).toEqual([409, "conflict"]);
    expect(holder(fake)).toBe(p.morgan);
  });

  it("Next_never_picks_the_visit_s_own_salesperson", async () => {
    const fake = startWith({}, queueOf(p.riley, [p.morgan, "Away"]));
    expect(refusal(await handOver("next"))).toEqual([409, "no-salesperson-available"]);
    expect(holder(fake)).toBe(p.riley);
  });

  it("Me_takes_the_visit_and_nobody_s_turn", async () => {
    const fake = startWith();
    expect((await handOver("me")).data).toEqual({ salespersonId: p.me });
    expect(queue(fake)).toEqual([[p.riley, "Available"], [p.morgan, "Available"], [p.me, "WithCustomer"]]);
    expect((await handOver("me", p.me)).data).toEqual({ salespersonId: p.me });
    const nobody = startWith({ salespersonId: null, salespersonName: null });
    expect((await handOver("me", null)).response.status).toBe(200);
    expect(holder(nobody)).toBe(p.me);
  });

  it("Me_by_someone_who_cannot_take_customers_is_400_on_to", async () => {
    const fake = startWith();
    const me = fake.state.showroom.people[p.me];
    if (me !== undefined) me.canTakeCustomers = false;
    expect((await handOver("me")).error).toMatchObject({ status: 400, errors: { to: "You cannot take customers at this store." } });
    expect(holder(fake)).toBe(p.riley);
  });

  it("A_store_outside_the_permission_is_404_and_an_ended_visit_409_conflict", async () => {
    startWith({ departedAt: "2026-12-18T14:50:00Z", outcome: "Sold" });
    expect(refusal(await handOver("next"))).toEqual([409, "conflict"]);
    startWith({}, undefined, { stores: [crmStore({ ...manager, permissions: ["lead.read"] }), crmStore({ rooftopId: bay, name: "Bay Motors", permissions: managerCodes })] });
    expect(refusal(await call())).toEqual([404, "not-found"]);
    expect(refusal(await handOver("me"))).toEqual([404, "not-found"]);
  });
});
