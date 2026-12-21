import { describe, expect, it } from "vitest";
import { canAssignFrom, forwardStages, isOpenStage, leadTransitions, type LeadStatus, type OpportunityStage } from "./leadTransitions";

describe("leadTransitions", () => {
  it.each<[LeadStatus, LeadStatus[]]>([
    ["New", ["Working", "Bad", "Lost"]],
    ["Working", ["Converted", "Bad", "Lost"]],
    ["Duplicate", ["Working"]],
    ["Converted", []],
    ["Bad", []],
    ["Lost", []],
  ])("Each_status_offers_the_server_s_moves: %s", (status, moves) => {
    expect(leadTransitions(status)).toEqual(moves);
  });

  it.each<[OpportunityStage, OpportunityStage[]]>([
    ["New", ["Contacted", "AppointmentSet", "Showed", "Demo", "WriteUp"]],
    ["Contacted", ["AppointmentSet", "Showed", "Demo", "WriteUp"]],
    ["AppointmentSet", ["Showed", "Demo", "WriteUp"]],
    ["Showed", ["Demo", "WriteUp"]],
    ["Demo", ["WriteUp"]],
    ["WriteUp", []],
    ["Sold", []],
    ["Lost", []],
  ])("Forward_stages_are_the_later_open_ones: %s", (stage, later) => {
    expect(forwardStages(stage)).toEqual(later);
    expect(forwardStages(stage)).not.toContain("Sold");
    expect(forwardStages(stage)).not.toContain("Lost");
  });

  it("Open_stages_are_all_but_Sold_and_Lost", () => {
    expect((["New", "Contacted", "AppointmentSet", "Showed", "Demo", "WriteUp"] as const).every(isOpenStage)).toBe(true);
    expect(isOpenStage("Sold")).toBe(false);
    expect(isOpenStage("Lost")).toBe(false);
  });

  it("Assigning_is_offered_on_New_Working_and_Duplicate_only", () => {
    expect((["New", "Working", "Duplicate"] as const).every(canAssignFrom)).toBe(true);
    expect((["Converted", "Bad", "Lost"] as const).some(canAssignFrom)).toBe(false);
  });
});
