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

  describe("people", () => {
    const south = { rooftopId: fakeRooftopId(2), name: "Example South Store" };
    const two = [north, south];
    const personId = "00000000-0000-4000-8000-0000000f0002";
    const about = (action: string, person: Partial<NonNullable<AdminHistory["person"]>> = {}, actor = "Dana Example", in2 = stores) =>
      historySentence(
        historyRow({
          what: "Person",
          action,
          actor,
          settingKey: null,
          person: { personId, personName: "Sam Example", before: null, after: null, administrator: null, ...person },
        }),
        in2,
      );
    const at = (rooftopId: string, ...roles: string[]) => ({ rooftopId, roles });

    it("Every_people_action_has_its_sentence", () => {
      const cases: [string, string][] = [
        ["People:InvitationSent", "Dana Example sent Sam Example's invitation again."],
        ["People:InvitationWithdrawn", "Dana Example withdrew Sam Example's invitation."],
        ["People:InvitedAgain", "Dana Example invited Sam Example again."],
        ["People:NameChanged", "Dana Example changed Sam Example's name."],
        ["People:MadeAdministrator", "Dana Example made Sam Example an administrator."],
        ["People:NoLongerAdministrator", "Dana Example switched off Administrator for Sam Example."],
        ["People:Deactivated", "Dana Example deactivated Sam Example."],
        ["People:Reactivated", "Dana Example reactivated Sam Example."],
        ["People:Invited", "Dana Example invited Sam Example."],
        ["People:RolesChanged", "Dana Example changed Sam Example's roles."],
        ["People:TwoFactorReset", "Dana Example reset Sam Example's two-factor."],
        ["People:Promoted", "Dana Example made a change to Sam Example (People:Promoted)."],
      ];
      for (const [action, expected] of cases) expect(about(action)).toBe(expected);
      // The staff console's re-send: an invitation sent again by DealerDynamo staff.
      expect(about("Ops:ResendInvite", {}, staffActor)).toBe("DealerDynamo staff sent Sam Example's invitation again.");
      // Staff resetting two-factor, making an administrator and inviting one: the same sentences, with the staff actor.
      expect(about("People:TwoFactorReset", {}, staffActor)).toBe("DealerDynamo staff reset Sam Example's two-factor.");
      expect(about("People:MadeAdministrator", {}, staffActor)).toBe("DealerDynamo staff made Sam Example an administrator.");
      expect(about("People:Invited", { administrator: true, after: [] }, staffActor)).toBe(
        "DealerDynamo staff invited Sam Example as an administrator.",
      );
      // A person not found any more, or with a blank name, is "someone".
      expect(about("People:Deactivated", { personName: null })).toBe("Dana Example deactivated someone.");
      expect(about("People:Invited", { personName: "" })).toBe("Dana Example invited someone.");
      expect(about("People:NameChanged", { personName: "   " })).toBe("Dana Example changed someone's name.");
      expect(about("People:TwoFactorReset", { personName: null }, staffActor)).toBe("DealerDynamo staff reset someone's two-factor.");
    });

    it("An_invitation_says_as_what", () => {
      expect(about("People:Invited", { administrator: true, after: [] })).toBe("Dana Example invited Sam Example as an administrator.");
      expect(about("People:Invited", { administrator: false, after: [at(north.rooftopId, "Salesperson")] })).toBe(
        "Dana Example invited Sam Example as Salesperson at Example North Store.",
      );
      expect(about("People:Invited", { administrator: true, after: [at(north.rooftopId, "Salesperson", "BDC Agent", "Sales Manager")] })).toBe(
        "Dana Example invited Sam Example as an administrator, and as Salesperson, BDC Agent and Sales Manager at Example North Store.",
      );
      expect(
        about(
          "People:Invited",
          { administrator: false, after: [at(north.rooftopId, "Salesperson"), at(south.rooftopId), at(unlisted, "Technician", "Office")] },
          "Dana Example",
          two,
        ),
      ).toBe("Dana Example invited Sam Example as Salesperson at Example North Store, and as Technician and Office at a store not on your list.");
    });

    it("A_roles_change_says_what_changed_at_each_store", () => {
      expect(about("People:RolesChanged", { before: [at(north.rooftopId, "Salesperson")], after: [at(north.rooftopId, "Salesperson", "Sales Manager")] })).toBe(
        "Dana Example changed Sam Example's roles at Example North Store from Salesperson to Salesperson and Sales Manager.",
      );
      expect(about("People:RolesChanged", { before: [at(north.rooftopId, "Salesperson")], after: [] })).toBe(
        "Dana Example changed Sam Example's roles at Example North Store from Salesperson to no roles.",
      );
      expect(
        about(
          "People:RolesChanged",
          {
            before: [at(north.rooftopId, "Salesperson"), at(south.rooftopId, "Technician")],
            after: [at(north.rooftopId, "Sales Manager"), at(south.rooftopId, "Technician")],
          },
          "Dana Example",
          two,
        ),
      ).toBe("Dana Example changed Sam Example's roles at Example North Store from Salesperson to Sales Manager.");
      expect(
        about(
          "People:RolesChanged",
          { before: [at(north.rooftopId, "Salesperson")], after: [at(north.rooftopId, "Sales Manager"), at(south.rooftopId, "Technician")] },
          "Dana Example",
          two,
        ),
      ).toBe("Dana Example changed Sam Example's roles: at Example North Store from Salesperson to Sales Manager; at Example South Store from no roles to Technician.");
      // Nothing to compare, or nothing that differs: the plain sentence.
      expect(about("People:RolesChanged", { before: null, after: [at(north.rooftopId, "Office")] })).toBe("Dana Example changed Sam Example's roles.");
      expect(about("People:RolesChanged", { before: [at(north.rooftopId, "Office")], after: [at(north.rooftopId, "Office")] })).toBe(
        "Dana Example changed Sam Example's roles.",
      );
    });
  });
});
