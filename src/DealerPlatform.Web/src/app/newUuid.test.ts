import { afterEach, describe, expect, it, vi } from "vitest";
import { newUuid } from "./newUuid";

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("newUuid", () => {
  it("is a version 4 UUID built from the given random bytes", () => {
    expect(newUuid((bytes) => bytes.fill(0xab))).toBe("abababab-abab-4bab-abab-abababababab");
  });

  it("needs no randomUUID, which a page on plain http does not have", () => {
    const real = globalThis.crypto;
    vi.stubGlobal("crypto", { getRandomValues: (bytes: Uint8Array<ArrayBuffer>) => real.getRandomValues(bytes) });
    const made = [newUuid(), newUuid()];
    for (const id of made) expect(id).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
    expect(made[0]).not.toBe(made[1]);
  });
});
