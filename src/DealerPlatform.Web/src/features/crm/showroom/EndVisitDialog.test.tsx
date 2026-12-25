import { onlineManager } from "@tanstack/react-query";
import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it } from "vitest";
import { crmStore, crmStoreIds, exampleStore } from "../../../test/fixtures/crm";
import { fakeRealtime } from "../../../test/fakeRealtime";
import { ReadMeAgain } from "../../../test/ReadMeAgain";
import { renderCrmArea } from "../../../test/crmArea";
import { maxOpenVisits, queueOf, showroomPeople as p, visitOf, type BoardVisit } from "../../../test/fixtures/crmShowroom";
import { comeBack, failure, floorShown, gets, heldLimits, here, hereHeading, left, meReads, noAxeViolations, openFloor, paths, returnToWindow, storeId, visitors, writes } from "../../../test/crmShowroomPage";
import { appSettled } from "../../../test/settled";

/** The End visit dialog (CRM showroom design 5.4): what it asks, each way a save can end, and a visit that ends under it. */
const jordan = visitOf(1);
const taylor = visitOf(2, { arrivedAt: "2026-12-18T14:40:00Z" });
const unclear = "We could not tell whether the visit was ended.";
const endedByOther = "Someone already ended this visit.";
const forbidden = "You no longer have access to this.";

const user = () => userEvent.setup();
const opener = (name: string) => screen.getByRole("button", { name: `End visit: ${name}` });
const dialog = () => screen.getByRole("dialog", { name: "End visit" });
const outcome = () => within(dialog()).getByRole("textbox", { name: /Outcome/ });
const press = (name: string) => within(dialog()).getByRole("button", { name });
const buttons = () => within(dialog()).getAllByRole("button").map((b) => b.textContent);
const ended = (visit: BoardVisit, by = "Sold"): BoardVisit => ({ ...visit, departedAt: "2026-12-18T14:58:00Z", outcome: by });

async function openDialog(visits: BoardVisit[] = [jordan, taylor], options: Parameters<typeof openFloor>[1] = {}, name = "Jordan Sample") {
  const app = openFloor(visits, options);
  await floorShown();
  await user().click(opener(name));
  return app;
}
/** Reads who is signed in again; the button is behind the dialog, so not through a pointer. */
const readMe = () => {
  act(() => {
    screen.getByText("Test: read who I am again").click();
  });
};
const onlyClose = async () => {
  expect(buttons()).toEqual(["Close"]);
  expect(dialog().contains(document.activeElement)).toBe(true);
  await noAxeViolations();
};

afterEach(() => {
  onlineManager.setOnline(true);
});

describe("End visit", () => {
  it("Names_both_people_and_asks_for_an_outcome_of_at_most_200_characters", async () => {
    const u = user();
    const app = await openDialog();
    expect(dialog()).toHaveTextContent("Jordan Sample, with Riley Example.");
    expect(within(dialog()).getByText("0 of 200 characters")).toBeInTheDocument();
    await noAxeViolations();
    await u.click(press("End visit"));
    expect(within(dialog()).getByText("Say how the visit ended.")).toBeInTheDocument();
    expect(outcome()).toHaveFocus();
    await noAxeViolations();
    await u.click(outcome());
    await u.paste("x".repeat(201));
    expect(within(dialog()).getByText("201 of 200 characters")).toBeInTheDocument();
    await u.click(press("End visit"));
    expect(within(dialog()).getByText("Shorten the outcome: at most 200 characters.")).toBeInTheDocument();
    expect(outcome()).toHaveFocus();
    await u.clear(outcome());
    await u.type(outcome(), "   ");
    await u.keyboard("{Enter}");
    expect(within(dialog()).getByText("Say how the visit ended.")).toBeInTheDocument();
    expect(writes(app)).toEqual([]);
  });

  it("The_outcome_s_error_goes_as_soon_as_the_text_is_right", async () => {
    const u = user();
    await openDialog();
    await u.click(press("End visit"));
    const missing = "Say how the visit ended.";
    const tooLong = "Shorten the outcome: at most 200 characters.";
    expect(within(dialog()).getByText(missing)).toBeInTheDocument();
    await u.type(outcome(), "S");
    expect(within(dialog()).queryByText(missing)).not.toBeInTheDocument();
    expect(outcome()).not.toHaveAttribute("aria-invalid", "true");
    // Without an earlier error nothing is said while typing.
    await u.clear(outcome());
    await u.paste("x".repeat(201));
    expect(within(dialog()).queryByText(tooLong)).not.toBeInTheDocument();
    await u.click(press("End visit"));
    expect(within(dialog()).getByText(tooLong)).toBeInTheDocument();
    await u.type(outcome(), "{Backspace}");
    expect(within(dialog()).queryByText(tooLong)).not.toBeInTheDocument();
    expect(outcome()).not.toHaveAttribute("aria-invalid", "true");
  });

  it("Each_quick_choice_fills_the_text", async () => {
    const u = user();
    await openDialog();
    await u.type(outcome(), "Something else");
    for (const choice of ["Sold", "Left a deposit", "Will come back", "Left without buying", "Went to finance"]) {
      await u.click(press(choice));
      expect(outcome()).toHaveValue(choice);
      expect(within(dialog()).getAllByRole("button", { pressed: true }).map((b) => b.textContent)).toEqual([choice]);
    }
    await noAxeViolations();
    await u.type(outcome(), ", back at 5");
    expect(within(dialog()).queryAllByRole("button", { pressed: true })).toEqual([]);
  });

  it("Saving_moves_the_visit_frees_the_salesperson_and_focuses_the_heading", async () => {
    const u = user();
    const app = await openDialog([jordan], { showroom: { queues: { [storeId]: queueOf(p.morgan, [p.riley, "WithCustomer"]) } } });
    expect(screen.getByText("With a customer")).toBeInTheDocument();
    await u.type(outcome(), "  Test drive, will call  ");
    await u.keyboard("{Enter}");
    await waitFor(() => {
      expect(hereHeading()).toHaveFocus();
    });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(app).map((r) => [r.path, r.body])).toEqual([[paths.end(jordan), { outcome: "Test drive, will call" }]]);
    expect(screen.getAllByText("Visit ended.")).not.toHaveLength(0);
    expect(here()).toHaveTextContent("Nobody is in the showroom.");
    await waitFor(() => {
      expect(left()).toHaveTextContent("Test drive, will call");
    });
    expect(screen.queryByText("With a customer")).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("After_saving_focus_is_on_the_heading_also_with_others_still_here", async () => {
    const u = user();
    await openDialog();
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    await waitFor(() => {
      expect(hereHeading()).toHaveFocus();
    });
    expect(visitors(here())).toEqual(["Taylor Mock"]);
  });

  it("Ending_a_visit_of_another_day_says_which_day_lists_it", async () => {
    const u = user();
    await openDialog([visitOf(3, { arrivedAt: "2026-12-17T19:10:00Z" })], {}, "Drew Sample");
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    expect(await screen.findAllByText("Visit ended. It is listed under 17 Dec 2026, the day it began.")).not.toHaveLength(0);
    await noAxeViolations();
  });

  it("Cancel_changes_nothing_and_returns_to_the_button", async () => {
    const u = user();
    const app = await openDialog();
    await u.type(outcome(), "Sold");
    await u.click(press("Cancel"));
    await waitFor(() => {
      expect(opener("Jordan Sample")).toHaveFocus();
    });
    expect(writes(app)).toEqual([]);
    await u.click(opener("Jordan Sample"));
    expect(outcome()).toHaveValue("");
  });

  it("Already_ended_says_so_reloads_and_leaves_only_Close", async () => {
    const u = user();
    const app = await openDialog();
    await u.type(outcome(), "Will come back");
    app.crm.state.showroom.visits[storeId] = [ended(jordan), taylor];
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText(endedByOther)).toBeInTheDocument();
    expect(outcome()).toHaveValue("Will come back");
    expect(outcome()).toHaveAttribute("readonly");
    await onlyClose();
    await u.click(press("Close"));
    // The row went, and the next one is another customer's: the heading.
    await waitFor(() => {
      expect(hereHeading()).toHaveFocus();
    });
    expect(visitors(here())).toEqual(["Taylor Mock"]);
    expect(visitors(left())).toEqual(["Jordan Sample"]);
    expect(writes(app)).toHaveLength(1);
  });

  // Review Focus 5.
  it("The_dialog_stays_and_says_so_when_a_re_read_takes_the_visit_away", async () => {
    const u = user();
    const app = await openDialog([jordan]);
    await u.type(outcome(), "Left a dep");
    await returnToWindow();
    expect(within(dialog()).queryByText(endedByOther)).not.toBeInTheDocument();
    app.crm.state.showroom.visits[storeId] = [ended(jordan)];
    await returnToWindow();
    expect(within(dialog()).getByText(endedByOther)).toBeInTheDocument();
    expect(outcome()).toHaveValue("Left a dep");
    await onlyClose();
    await u.click(outcome());
    await u.keyboard("{Enter}");
    await u.click(press("Close"));
    await waitFor(() => {
      expect(hereHeading()).toHaveFocus();
    });
    expect(writes(app)).toEqual([]);
  });

  it("A_re_read_during_my_own_save_does_not_say_someone_ended_it", async () => {
    const u = user();
    const app = await openDialog([jordan]);
    await u.click(press("Sold"));
    const held = app.crm.hold("POST", paths.end(jordan));
    // Twice before the screen has changed: the second press must not end the wait for the first.
    act(() => {
      press("End visit").click();
      press("End visit").click();
    });
    await held.arrived;
    // The server has done it, a read says so first, and only then the answer comes.
    app.crm.state.showroom.visits[storeId] = [ended(jordan)];
    comeBack();
    await waitFor(() => {
      expect(screen.getByText("Nobody is in the showroom.")).toBeInTheDocument();
    });
    expect(within(dialog()).queryByText(endedByOther)).not.toBeInTheDocument();
    expect(press("End visit")).toHaveAttribute("aria-disabled", "true");
    held.release();
    expect(await within(dialog()).findByText(endedByOther)).toBeInTheDocument();
  });

  it("A_visit_pushed_out_by_the_cap_is_not_called_ended", async () => {
    const u = user();
    const many = Array.from({ length: maxOpenVisits }, (_, i) => visitOf(i + 10, { customerName: `Visitor ${String(i)} Sample`, arrivedAt: new Date(Date.UTC(2026, 11, 18, 11, i)).toISOString() }));
    const oldest = visitOf(1, { arrivedAt: "2026-12-18T10:00:00Z" });
    const app = await openDialog([oldest, ...many.slice(1)]);
    app.crm.state.showroom.visits[storeId] = [oldest, ...many];
    await returnToWindow();
    expect(here()).not.toHaveTextContent("Jordan Sample");
    expect(within(dialog()).queryByText(endedByOther)).not.toBeInTheDocument();
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.crm.state.showroom.visits[storeId]?.find((v) => v.id === oldest.id)?.outcome).toBe("Sold");
  }, 20_000);

  it("Unclear_with_the_visit_cut_off_by_the_cap_does_not_say_what_the_list_shows", async () => {
    const u = user();
    const many = Array.from({ length: maxOpenVisits }, (_, i) => visitOf(i + 10, { arrivedAt: new Date(Date.UTC(2026, 11, 18, 11, i)).toISOString() }));
    const oldest = visitOf(1, { arrivedAt: "2026-12-18T10:00:00Z" });
    const app = await openDialog([oldest, visitOf(9)]);
    app.crm.state.showroom.visits[storeId] = [oldest, ...many];
    app.crm.state.showroom.failing = [failure("POST", "/depart", 500, "server-error")];
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText("The list was read again. Check it before you try again.")).toBeInTheDocument();
    expect(within(dialog()).getByText(unclear)).toBeInTheDocument();
    expect(press("End visit")).toBeInTheDocument();
    await noAxeViolations(dialog());
  }, 20_000);

  it("Unclear_and_still_open_keeps_the_text_and_sends_nothing_again", async () => {
    const u = user();
    const app = await openDialog([jordan], { showroom: { failing: [failure("POST", "/depart", 502, "bad-gateway")] } });
    await u.type(outcome(), "Will come back");
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText(unclear)).toBeInTheDocument();
    expect(dialog()).toHaveTextContent("The list was read again and still shows it.");
    expect(outcome()).toHaveValue("Will come back");
    await noAxeViolations();
    expect(writes(app)).toHaveLength(1);
    expect(gets(app, paths.open)).toHaveLength(2);
    await u.click(press("End visit"));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(app.crm.state.showroom.visits[storeId]?.[0]?.outcome).toBe("Will come back");
  });

  it.each([
    ["a_500", 500],
    ["no_answer", 0],
  ])("Unclear_after_%s_and_gone_does_not_blame_someone_else", async (_what, code) => {
    const u = user();
    const app = await openDialog([jordan], { showroom: { failing: [failure("POST", "/depart", code, "server-error", { afterCommit: true })] } });
    await u.type(outcome(), "Sold");
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText("The visit has ended.")).toBeInTheDocument();
    expect(dialog()).toHaveTextContent("We could not tell whether your outcome was the one saved.");
    expect(within(dialog()).queryByText(endedByOther)).not.toBeInTheDocument();
    expect(outcome()).toHaveValue("Sold");
    await onlyClose();
    expect(writes(app)).toHaveLength(1);
    await waitFor(() => {
      expect(visitorsBehind()).toEqual(["Jordan Sample"]);
    });
  });
  /** The rows of "Left on" while the dialog hides the page from the accessibility tree. */
  const visitorsBehind = () => [...document.querySelectorAll("[data-row] h3")].map((h) => h.textContent);

  // Final review B, I2.
  it("An_end_that_is_never_answered_lets_go_after_its_time_limit_and_can_be_sent_again", async () => {
    const limits = heldLimits();
    const app = await openDialog();
    app.crm.hold("POST", paths.end(jordan));
    await user().click(press("Sold"));
    await user().click(press("End visit"));
    await waitFor(() => {
      expect(writes(app)).toHaveLength(1);
    });
    limits.pass();
    expect(await within(dialog()).findByText(unclear)).toBeInTheDocument();
    await user().click(press("End visit"));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(writes(app)).toHaveLength(2);
  });

  it("Offline_it_does_not_claim_the_list_was_read_again", async () => {
    const u = user();
    const app = await openDialog([jordan], { showroom: { failing: [failure("POST", "/depart", 0, "", { afterCommit: true })] } });
    await u.click(press("Sold"));
    onlineManager.setOnline(false);
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText(unclear)).toBeInTheDocument();
    expect(dialog()).toHaveTextContent("We could not read the list again. Check your connection before you try again.");
    expect(within(dialog()).queryByText(/was read again/)).not.toBeInTheDocument();
    expect(gets(app, paths.open)).toHaveLength(1);
    await noAxeViolations();
    act(() => {
      onlineManager.setOnline(true);
    });
    expect(await within(dialog()).findByText("The visit has ended.")).toBeInTheDocument();
    expect(within(dialog()).queryByText(/could not read the list/)).not.toBeInTheDocument();
  });

  it("A_second_try_after_an_unclear_one_that_finds_it_ended_blames_nobody", async () => {
    const u = user();
    const app = await openDialog([jordan]);
    app.crm.state.showroom.failing = [failure("POST", "/depart", 500, "server-error", { afterCommit: true }), failure("GET", "/open-visits", 503, "service-unavailable")];
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText(/We could not read the list again/)).toBeInTheDocument();
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText("The visit has ended.")).toBeInTheDocument();
    expect(within(dialog()).queryByText(endedByOther)).not.toBeInTheDocument();
    await onlyClose();
    expect(writes(app)).toHaveLength(2);
  });

  it("Refused_before_the_work_says_it_was_not_ended", async () => {
    const u = user();
    const app = await openDialog([jordan], { showroom: { failing: [failure("POST", "/depart", 503, "service-unavailable")] } });
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText("The visit was not ended.")).toBeInTheDocument();
    expect(dialog()).toHaveTextContent("DealerDynamo is busy. Try again in a minute.");
    expect(outcome()).toHaveValue("Sold");
    await noAxeViolations();
    expect(writes(app)).toHaveLength(1);
  });

  it("The_server_s_own_refusal_of_the_outcome_is_said_at_the_field", async () => {
    const u = user();
    await openDialog([jordan], { showroom: { failing: [failure("POST", "/depart", 400, "validation-failed", { errors: { outcome: "Required, at most 200 characters." } })] } });
    await u.click(press("Sold"));
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText("Shorten the outcome: at most 200 characters.")).toBeInTheDocument();
    await waitFor(() => {
      expect(outcome()).toHaveFocus();
    });
    await noAxeViolations();
  });

  it.each([
    ["403", "nowhere", [crmStore({ ...exampleStore, permissions: ["lead.read"] })]],
    ["404", "at_this_store", [crmStore({ ...exampleStore, permissions: ["lead.read"] }), crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" })]],
  ])("A_%s_because_the_right_went_%s_reads_who_I_am_and_leaves_only_Close", async (_code, _where, next) => {
    const u = user();
    const app = await openDialog([jordan]);
    await u.type(outcome(), "Sold");
    const before = meReads(app);
    app.setStores(next);
    await u.click(press("End visit"));
    expect(await within(dialog()).findByText(forbidden)).toBeInTheDocument();
    await onlyClose();
    await waitFor(() => {
      expect(meReads(app)).toBe(before + 1);
    });
    await u.click(press("Close"));
    await waitFor(() => {
      expect(hereHeading()).toHaveFocus();
    });
    expect(screen.queryByRole("button", { name: /End visit/ })).not.toBeInTheDocument();
    expect(writes(app)).toHaveLength(1);
  });

  it("Two_presses_send_one_and_nothing_closes_the_dialog_meanwhile", async () => {
    const u = user();
    const app = await openDialog([jordan]);
    await u.type(outcome(), "Sold");
    const held = app.crm.hold("POST", paths.end(jordan));
    act(() => {
      press("End visit").click();
      press("End visit").click();
    });
    await held.arrived;
    await u.keyboard("{Escape}");
    await u.click(press("Cancel"));
    // What is being saved cannot change under it.
    await u.type(outcome(), " later");
    expect(outcome()).toHaveValue("Sold");
    await u.keyboard("{Enter}");
    expect(dialog()).toBeInTheDocument();
    held.release();
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(writes(app)).toHaveLength(1);
  });

  it("A_store_switch_during_the_save_says_the_answer_with_the_store_s_name", async () => {
    const [bay, harbor] = [crmStoreIds.bay, crmStoreIds.harbor];
    const app = renderCrmArea("/crm/showroom", {
      stores: [crmStore({ rooftopId: bay, name: "Bay Motors" }), crmStore({ rooftopId: harbor, name: "Harbor Motors" })],
      crm: { showroom: { visits: { [bay]: [jordan], [harbor]: [taylor] } } },
      extra: <ReadMeAgain />,
    });
    await floorShown();
    const u = user();
    await u.click(opener("Jordan Sample"));
    await u.type(outcome(), "Sold");
    const held = app.crm.hold("POST", paths.end(jordan));
    await u.click(press("End visit"));
    await held.arrived;
    // The dialog covers the page: the store goes as it does when the person loses it. The server still lets this save through.
    app.account.state.stores = [crmStore({ rooftopId: harbor, name: "Harbor Motors" })];
    readMe();
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    held.release();
    await waitFor(() => {
      expect(app.crm.state.showroom.visits[bay]?.[0]?.outcome).toBe("Sold");
    });
    await appSettled();
    expect(visitors(here())).toEqual(["Taylor Mock"]);
    expect(await screen.findAllByText("Bay Motors: Visit ended.")).not.toHaveLength(0);
  });

  /** A visit is being ended at Bay Motors when "Open the showroom" of a visit at Harbor Motors is pressed. */
  async function leftDuringTheSave(failing: ReturnType<typeof failure>[]) {
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { showroom: { visits: { [bay.rooftopId]: [jordan] }, failing } }, extra: <ReadMeAgain /> });
    await floorShown();
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    await user().click(opener("Jordan Sample"));
    await user().click(press("Sold"));
    const held = app.crm.hold("POST", paths.end(jordan));
    await user().click(press("End visit"));
    await held.arrived;
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.showroom.visit_started", { visitId: visitOf(9).id, rooftopId: harbor.rooftopId, salespersonId: p.me, actorUserId: p.avery });
    });
    // No stylesheet here: the page under a dialog takes no clicks, the toasts do.
    await userEvent.setup({ pointerEventsCheck: 0 }).click(screen.getByRole("link", { name: "Open the showroom", hidden: true }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    return { app, held };
  }

  it.each([
    ["saved", [], "Bay Motors: Visit ended."],
    ["unclear", [failure("POST", "/depart", 500, "server-error", { afterCommit: true })], `Problem: Bay Motors: ${unclear}`],
    ["already_ended", [failure("POST", "/depart", 409, "visit-already-ended")], `Warning: Bay Motors: ${endedByOther}`],
    ["not_ended", [failure("POST", "/depart", 403, "forbidden")], `Problem: Bay Motors: The visit was not ended. ${forbidden}`],
  ])("Leaving_during_the_save_the_answer_is_still_said_%s", async (_what, failing, said) => {
    const { held } = await leftDuringTheSave(failing);
    held.release();
    await waitFor(() => {
      expect(screen.getByRole("region", { name: "Notifications" })).toHaveTextContent(said);
    });
  });

  it("The_answer_is_not_said_to_the_next_person_who_signs_in", async () => {
    const { app, held } = await leftDuringTheSave([failure("POST", "/depart", 409, "visit-already-ended")]);
    const read = app.crm.hold("GET", `/api/showroom/${crmStoreIds.bay}/open-visits`);
    held.release();
    await read.arrived;
    app.account.state.userId = "00000000-0000-4000-8000-0000000000b2";
    readMe();
    await appSettled();
    read.release();
    await appSettled();
    expect(screen.queryByText(/already ended this visit/)).not.toBeInTheDocument();
  });

  it("Going_away_and_back_during_a_save_does_not_allow_a_second_one", async () => {
    const u = user();
    const [bay, harbor] = [crmStore({ rooftopId: crmStoreIds.bay, name: "Bay Motors" }), crmStore({ rooftopId: crmStoreIds.harbor, name: "Harbor Motors" })];
    const app = renderCrmArea("/crm/showroom", { stores: [bay, harbor], crm: { showroom: { visits: { [bay.rooftopId]: [jordan, taylor] } } }, extra: <ReadMeAgain /> });
    await floorShown();
    await u.click(opener("Jordan Sample"));
    await u.click(press("Sold"));
    const held = app.crm.hold("POST", paths.end(jordan));
    await u.click(press("End visit"));
    await held.arrived;
    app.account.state.stores = [harbor];
    readMe();
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    app.account.state.stores = [bay, harbor];
    readMe();
    await u.selectOptions(await screen.findByRole("combobox", { name: "Store" }), "Bay Motors");
    await screen.findByRole("button", { name: "End visit: Taylor Mock" });
    await u.click(opener("Taylor Mock"));
    expect(press("End visit")).toHaveAttribute("aria-disabled", "true");
    await u.type(outcome(), "Sold{Enter}");
    expect(writes(app)).toHaveLength(1);
    held.release();
    await waitFor(() => {
      expect(press("End visit")).not.toHaveAttribute("aria-disabled");
    });
    await u.click(press("End visit"));
    await waitFor(() => {
      expect(writes(app)).toHaveLength(2);
    });
  });

  it("The_right_to_end_visits_goes_under_the_open_dialog", async () => {
    const u = user();
    const app = await openDialog([jordan], { extra: <ReadMeAgain /> });
    await u.type(outcome(), "Sold");
    app.setStores([crmStore({ ...exampleStore, permissions: ["lead.read"] })]);
    readMe();
    expect(await within(dialog()).findByText(forbidden)).toBeInTheDocument();
    expect(outcome()).toHaveValue("Sold");
    await onlyClose();
    expect(writes(app)).toEqual([]);
  });

  it("The_ended_visit_leaves_the_list_before_it_is_read_again", async () => {
    const u = user();
    const app = await openDialog();
    await u.click(press("Sold"));
    const reread = app.crm.hold("GET", paths.open);
    await u.click(press("End visit"));
    await reread.arrived;
    await waitFor(() => {
      expect(visitors(here())).toEqual(["Taylor Mock"]);
    });
    reread.release();
    await appSettled();
    expect(visitors(here())).toEqual(["Taylor Mock"]);
  });

  it("A_read_begun_during_the_save_never_puts_the_visit_back", async () => {
    const u = user();
    const app = await openDialog();
    await u.click(press("Sold"));
    const save = app.crm.hold("POST", paths.end(jordan));
    await u.click(press("End visit"));
    await save.arrived;
    const early = app.crm.hold("GET", paths.open);
    comeBack();
    await early.arrived;
    const reread = app.crm.hold("GET", paths.open);
    save.release();
    await reread.arrived;
    const now = app.crm.state.showroom.visits[storeId] ?? [];
    // The early read answers late, with what it saw before the save.
    app.crm.state.showroom.visits[storeId] = [jordan, taylor];
    early.release();
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(visitors(here())).toEqual(["Taylor Mock"]);
    app.crm.state.showroom.visits[storeId] = now;
    reread.release();
    await appSettled();
    expect(visitors(here())).toEqual(["Taylor Mock"]);
  });
});
