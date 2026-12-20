import { describe, expect, it } from "vitest";
import { pickerPeople } from "./crmPeople";

describe("pickerPeople", () => {
  it("keeps_the_server_s_order_and_names_only", () => {
    expect(
      pickerPeople([
        { userId: "00000000-0000-4000-8000-0000000000b2", displayName: "Morgan Example" },
        { userId: "00000000-0000-4000-8000-0000000000b1", displayName: "Dana Example" },
      ]),
    ).toEqual([
      { id: "00000000-0000-4000-8000-0000000000b2", name: "Morgan Example" },
      { id: "00000000-0000-4000-8000-0000000000b1", name: "Dana Example" },
    ]);
  });
});
