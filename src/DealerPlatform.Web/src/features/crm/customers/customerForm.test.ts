import { describe, expect, it } from "vitest";
import { phoneKey } from "./customerForm";

/**
 * `phoneKey` against the server's own cases (`ContactPointsTests`, `ContactPoints.NormalizePhone`): a number the server keeps gives a
 * key, a number it refuses gives none (Task 14 review m5). The key is digits only, with the 1 for North American numbers.
 */
describe("phoneKey", () => {
  it.each([
    ["(555) 123-4567", "15551234567"],
    ["555.123.4567", "15551234567"],
    ["+1 555 123 4567", "15551234567"],
    ["1-555-123-4567 x12", "15551234567"],
    ["(212) 555-0123", "12125550123"],
    ["+44 20 7946 0958", "442079460958"],
    ["(555) 010-0023", "15550100023"],
    ["(555) 123-4567 ext. 9", "15551234567"],
  ])("keeps %s as the server does", (raw, key) => {
    expect(phoneKey(raw)).toBe(key);
  });

  it.each([
    "123",
    "(000) 000-0000",
    "111-111-1111",
    "(155) 123-4567",
    "(212) 055-1234",
    "(212) 155-1234",
    "+1 055 123 4567",
    "",
    "   ",
    "not a phone",
    "020 7946 0958",
    "+44 7777 777777",
    "777 777 7777",
    // Each North American rule on its own (the cases above often break two at once).
    "(055) 234-5678",
    "(155) 234-5678",
    "(212) 034-5678",
    "(212) 134-5678",
  ])("refuses %j as the server does", (raw) => {
    expect(phoneKey(raw)).toBeUndefined();
  });
});
