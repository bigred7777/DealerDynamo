import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeMe } from "../test/fakeAccount";
import { forgetAllStoreChoices, readStoreChoice, writeStoreChoice } from "./crmStoreChoice";

const bay = "00000000-0000-4000-8000-0000000000d2";
const other = "00000000-0000-4000-8000-0000000000b2";

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
});

describe("crmStoreChoice", () => {
  it("Keeps_the_store_id_only_per_user", () => {
    writeStoreChoice(fakeMe.userId, bay);
    expect(readStoreChoice(fakeMe.userId)).toBe(bay);
    expect(readStoreChoice(fakeMe.userId.toUpperCase())).toBe(bay);
    expect(readStoreChoice(other)).toBeUndefined();
    expect(sessionStorage.getItem(`dd.crm.store.${fakeMe.userId}`)).toBe(bay);
    expect(sessionStorage.length).toBe(1);
  });

  it("Forgetting_removes_every_kept_store_and_nothing_else", () => {
    writeStoreChoice(fakeMe.userId, bay);
    writeStoreChoice(other, bay);
    sessionStorage.setItem("dd.other.setting", "kept");
    forgetAllStoreChoices();
    expect(readStoreChoice(fakeMe.userId)).toBeUndefined();
    expect(readStoreChoice(other)).toBeUndefined();
    expect(sessionStorage.getItem("dd.other.setting")).toBe("kept");
    expect(sessionStorage.length).toBe(1);
  });

  it("Storage_that_throws_on_read_gives_no_choice", () => {
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("Test: storage refused");
    });
    expect(readStoreChoice(fakeMe.userId)).toBeUndefined();
  });

  it("Storage_that_throws_on_write_or_remove_is_ignored", () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("Test: storage full");
    });
    vi.spyOn(Storage.prototype, "removeItem").mockImplementation(() => {
      throw new Error("Test: storage refused");
    });
    expect(() => {
      writeStoreChoice(fakeMe.userId, bay);
    }).not.toThrow();
    expect(sessionStorage.length).toBe(0);
    setItem.mockRestore();
    sessionStorage.setItem(`dd.crm.store.${fakeMe.userId}`, bay);
    expect(() => {
      forgetAllStoreChoices();
    }).not.toThrow();
  });

  it("No_storage_at_all_gives_no_choice", () => {
    vi.spyOn(globalThis, "sessionStorage", "get").mockImplementation(() => {
      throw new Error("Test: storage disabled");
    });
    expect(readStoreChoice(fakeMe.userId)).toBeUndefined();
    expect(() => {
      writeStoreChoice(fakeMe.userId, bay);
      forgetAllStoreChoices();
    }).not.toThrow();
  });
});
