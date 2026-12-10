import { describe, expect, it } from "vitest";
import { createDealerSchema, mapServerErrors } from "./createDealerForm";

const valid = {
  name: " Lakeside Example Group ",
  rooftopName: "Lakeside Example Autos",
  dealerCode: "lsx-01",
  timeZone: "Eastern Standard Time",
  planCode: "crm",
  adminDisplayName: "Robin Example",
  adminEmail: " robin.admin@example.com ",
};

describe("new dealer form rules", () => {
  it("trims and accepts what the server accepts", () => {
    const parsed = createDealerSchema.parse({ ...valid, dealerCode: "Ab-#1 x", adminEmail: "a@b" });
    expect(parsed.name).toBe("Lakeside Example Group");
    expect(parsed.dealerCode).toBe("Ab-#1 x");
    expect(parsed.adminEmail).toBe("a@b");
    // Limits apply after trimming, as on the server.
    expect(createDealerSchema.safeParse({ ...valid, name: ` ${"n".repeat(100)} ` }).success).toBe(true);
    expect(createDealerSchema.safeParse({ ...valid, dealerCode: "d".repeat(40) }).success).toBe(true);
    expect(createDealerSchema.safeParse({ ...valid, adminEmail: `${"e".repeat(310)}@example.com` }).success).toBe(false);
  });

  it("refuses plans and zones the server does not know", () => {
    expect(createDealerSchema.safeParse({ ...valid, planCode: "gold" }).success).toBe(false);
    expect(createDealerSchema.safeParse({ ...valid, timeZone: "America/New_York" }).success).toBe(false);
  });
});

describe("mapServerErrors", () => {
  it("maps keys to fields whatever their case or nesting, and keeps the rest", () => {
    expect(
      mapServerErrors({
        Name: ["Too long."],
        "admin.Email": ["Not an address."],
        timeZone: ["Unknown."],
        rooftopName: ["One.", "Two."],
        mystery: ["Odd."],
      }),
    ).toEqual({
      fields: { name: "Too long.", adminEmail: "Not an address.", timeZone: "Unknown.", rooftopName: "One. Two." },
      other: ["Odd."],
    });
  });
});
