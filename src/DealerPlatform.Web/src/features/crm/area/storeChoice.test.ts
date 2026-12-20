import { afterEach, describe, expect, it } from "vitest";
import { fakeMe } from "../../../test/fakeAccount";
import type { MeRooftop } from "../crmTypes";
import { chooseStore, forgetStoreChoice, readStoreChoice, writeStoreChoice } from "./storeChoice";

const store = (id: string, name: string, permissions: string[]): MeRooftop => ({
  rooftopId: `00000000-0000-4000-8000-0000000000${id}`,
  name,
  roles: [],
  permissions,
  timeZone: "America/New_York",
});
const harbor = store("d1", "Harbor Motors", ["lead.read", "customer.read"]);
const bay = store("d2", "Bay Motors", ["customer.read"]);
const parts = store("d3", "Able Parts", ["report.read"]);
const me = { ...fakeMe, rooftops: [harbor, bay, parts] };

afterEach(() => {
  sessionStorage.clear();
});

describe("storeChoice", () => {
  it("Kept_id_is_accepted_when_it_is_still_a_CRM_store", () => {
    expect(chooseStore(me, bay.rooftopId)).toBe(bay);
    expect(chooseStore(me, bay.rooftopId.toUpperCase())).toBe(bay);
  });

  it("Unknown_or_non_CRM_id_is_replaced_by_the_default", () => {
    expect(chooseStore(me, "00000000-0000-4000-8000-0000000000ff")).toBe(harbor);
    expect(chooseStore(me, parts.rooftopId)).toBe(harbor);
    expect(chooseStore(me, undefined)).toBe(harbor);
    expect(chooseStore({ ...me, rooftops: [parts] }, parts.rooftopId)).toBeUndefined();
  });

  it("Keeps_the_store_id_only_per_user_and_forgets_it", () => {
    writeStoreChoice(fakeMe.userId, bay.rooftopId);
    expect(readStoreChoice(fakeMe.userId)).toBe(bay.rooftopId);
    expect(readStoreChoice(fakeMe.userId.toUpperCase())).toBe(bay.rooftopId);
    expect(readStoreChoice("00000000-0000-4000-8000-0000000000b2")).toBeUndefined();
    expect(sessionStorage.getItem(`dd.crm.store.${fakeMe.userId}`)).toBe(bay.rooftopId);
    expect(sessionStorage.length).toBe(1);
    forgetStoreChoice(fakeMe.userId);
    expect(readStoreChoice(fakeMe.userId)).toBeUndefined();
  });
});
