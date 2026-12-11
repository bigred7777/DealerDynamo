import { describe, expect, it } from "vitest";
import { historyRow, staffActor, type AdminHistory } from "../../../test/fixtures/admin";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import { historySentence } from "./historyWords";

const north = { rooftopId: fakeRooftopId(1), name: "Example North Store" };
const stores = [north];
const sentence = (row: Partial<AdminHistory>) => historySentence(historyRow(row), stores);
const unlisted = fakeRooftopId(7);

describe("historySentence", () => {
  it("Every_combination_has_its_sentence", () => {
    const cases: [Partial<AdminHistory>, string][] = [
      [{ action: "Insert", settingKey: "QuietHoursStart", rooftopId: north.rooftopId, actor: staffActor }, 'DealerDynamo staff set the setting "Sending starts" for Example North Store.'],
      [{ action: "Update", settingKey: "QuietHoursStart", rooftopId: north.rooftopId, actor: staffActor }, 'DealerDynamo staff changed the setting "Sending starts" for Example North Store.'],
      [{ action: "Update", settingKey: "QuietHoursEnd", rooftopId: null, actor: "Dana Example" }, 'Dana Example changed the setting "Sending ends" for your whole group.'],
      [{ action: "Delete", settingKey: "sms.senderName", rooftopId: north.rooftopId, actor: "Dana Example" }, 'Dana Example cleared Example North Store\'s own value for the setting "Texting sender name".'],
      [{ action: "Delete", settingKey: "sms.senderName", rooftopId: unlisted, actor: "Dana Example" }, 'Dana Example cleared a store\'s own value for the setting "Texting sender name" (a store not on your list).'],
      [{ action: "Delete", settingKey: null, rooftopId: north.rooftopId, actor: "DealerDynamo" }, "DealerDynamo cleared Example North Store's own value for a setting."],
      [{ action: "Delete", settingKey: null, rooftopId: null, actor: "DealerDynamo" }, "DealerDynamo cleared a setting."],
      [{ what: "ContractLimit", action: "Insert", rooftopId: north.rooftopId, actor: staffActor }, "DealerDynamo staff added a contract limit for Example North Store."],
      [{ what: "ContractLimit", action: "Update", rooftopId: null, actor: "DealerDynamo" }, "DealerDynamo changed when a contract limit ends for your whole group."],
      [{ what: "Connection", action: "Insert", rooftopId: null, actor: staffActor }, "DealerDynamo staff set up a messaging connection for your whole group."],
      [{ what: "Connection", action: "Update", rooftopId: north.rooftopId, actor: "Dana Example" }, "Dana Example updated a messaging connection for Example North Store."],
      [{ what: "Connection", action: "Update", rooftopId: null, actor: "DealerDynamo" }, "DealerDynamo updated a messaging connection for your whole group."],
      [{ what: "AccountStatus", action: "Ops:SetTenantStatus" }, "DealerDynamo staff changed your account status."],
      [{ what: "StaffView", action: "Ops:ImpersonationStart" }, "DealerDynamo staff started viewing your administration area."],
      [{ what: "StaffView", action: "Ops:ImpersonationEnd" }, "DealerDynamo staff stopped viewing your administration area."],
    ];
    for (const [row, expected] of cases) expect(sentence(row)).toBe(expected);
  });

  it("Unknown_parts_are_named_by_their_codes", () => {
    expect(sentence({ action: "SoftDelete", settingKey: "QuietHoursEnd", rooftopId: null })).toBe(
      'Dana Example made a change to the setting "Sending ends" for your whole group (SoftDelete).',
    );
    expect(sentence({ what: "ContractLimit", action: "Delete", rooftopId: north.rooftopId })).toBe(
      "Dana Example made a change to a contract limit for Example North Store (Delete).",
    );
    expect(sentence({ what: "Connection", action: "Delete", rooftopId: unlisted })).toBe(
      "Dana Example made a change to a messaging connection for a store not on your list (Delete).",
    );
    expect(sentence({ what: "AccountStatus", action: "Ops:Other" })).toBe("DealerDynamo staff made a change to your account status (Ops:Other).");
    expect(sentence({ what: "StaffView", action: "Ops:Other" })).toBe("DealerDynamo staff made a change to a staff view (Ops:Other).");
    expect(sentence({ what: "Widget" as AdminHistory["what"], action: "Insert" })).toBe("Dana Example made a change (Widget, Insert).");
    expect(sentence({ action: "Update", settingKey: "future.setting", rooftopId: null })).toBe(
      'Dana Example changed the setting "future.setting" for your whole group.',
    );
    expect(sentence({ action: "Insert", settingKey: null, rooftopId: north.rooftopId })).toBe("Dana Example set a setting for Example North Store.");
  });

  it("The_actor_is_shown_exactly_as_sent", () => {
    // Never "You", never a staff member's name: the server sends a display name, "DealerDynamo staff" or "DealerDynamo".
    expect(sentence({ actor: "Dana Example" })).toMatch(/^Dana Example changed/);
    expect(sentence({ actor: "DealerDynamo" })).toMatch(/^DealerDynamo changed/);
  });
});
