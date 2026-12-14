import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { http, HttpResponse, type HttpHandler } from "msw";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import {
  activePerson,
  atStore,
  deactivatedPerson,
  defaultAdministrator,
  fakePersonId,
  invitedPerson,
  roleId,
  withdrawnPerson,
  type PersonFixture,
} from "../../../test/fixtures/people";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { paths } from "../../../app/paths";
import { RequireDealerAdmin } from "../../../app/RequireStaff";
import { routes } from "../../../app/routes";
import { fakeAccountServer } from "../../../test/fakeAccount";
import { fakeAdminServer } from "../../../test/fixtures/admin";
import { fakePeople } from "../../../test/fixtures/people";
import { renderApp } from "../../../test/renderApp";
import { withRouteElement } from "../../../test/routeTable";
import { server } from "../../../test/server";
import { renderPeopleArea, peopleTenantId, type PeopleAreaOptions } from "../../../test/peopleArea";
import { AdminShell } from "../area/AdminShell";
import { DealerAdminProvider } from "../area/DealerAdminProvider";

const north = fakeRooftopId(1);
const dana = defaultAdministrator;
const sam = activePerson(2, { displayName: "Sam Example", email: "sam.example@example.com", stores: [atStore(north, "Salesperson")] });
const ivy = invitedPerson(3, { displayName: "Ivy Example", email: "ivy.example@example.com", invitationExpiresAt: "2026-12-20T12:00:00Z" });
const old = invitedPerson(4, {
  displayName: "Olive Example",
  email: "olive.example@example.com",
  invitationExpiresAt: "2026-12-12T12:00:00Z",
});
const wren = withdrawnPerson(5, { displayName: "Wren Example", email: "wren.example@example.com" });
const finn = deactivatedPerson(6, { displayName: "Finn Example", email: "finn.example@example.com" });
const everyone = [dana, sam, ivy, old, wren, finn];

function renderPerson(person: PersonFixture | string, options: PeopleAreaOptions = {}) {
  const id = typeof person === "string" ? person : person.id;
  return renderPeopleArea((base) => base.person(id), { people: everyone, ...options });
}

const button = (name: string) => screen.queryByRole("button", { name });
const actionNames = () =>
  within(screen.getByRole("region", { name: screen.getByRole("heading", { level: 1 }).textContent }))
    .queryAllByRole("button")
    .map((b) => b.textContent);
const detail = (term: string) => {
  const dt = screen.getAllByRole("term").find((t) => t.textContent === term);
  return dt?.nextElementSibling?.textContent;
};
const writes = (fake: ReturnType<typeof renderPerson>["fake"]) =>
  fake.requests.filter((r) => r.method !== "GET").map((r) => `${r.method} ${r.path}`);

async function noticeSays(text: string) {
  const title = await screen.findByText(text);
  await waitFor(() => {
    expect(title.closest("[tabindex='-1']")).toHaveFocus();
  });
}

describe("PersonPage", () => {
  it("Shows_an_active_person_with_Edit_Reset_two_factor_and_Deactivate", async () => {
    renderPerson(sam);
    expect(await screen.findByRole("heading", { level: 1, name: "Sam Example" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Breadcrumb" })).toHaveTextContent("PeopleSam Example");
    expect(detail("Email address")).toBe("sam.example@example.com");
    expect(detail("Status")).toBe("Active");
    expect(detail("Administrator")).toBe("No");
    expect(detail("Roles")).toBe("Salesperson");
    expect(actionNames()).toEqual(["Edit", "Reset two-factor", "Deactivate"]);
    expect(document.title).toContain("Sam Example");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Each_state_has_its_actions", async () => {
    const cases: [PersonFixture, string, string[]][] = [
      [ivy, "Invited. The invitation expires 20 Dec 2026.", ["Send again", "Withdraw invitation", "Edit"]],
      [old, "Invited. The invitation expired. Send again to give them a new link.", ["Send again", "Withdraw invitation", "Edit"]],
      [wren, "Invitation withdrawn. They never joined.", ["Invite again", "Edit"]],
      [finn, "Deactivated", ["Reactivate", "Edit"]],
    ];
    for (const [person, status, actions] of cases) {
      const { unmount } = renderPerson(person);
      await screen.findByRole("heading", { level: 1, name: person.displayName });
      expect(detail("Status")).toBe(status);
      expect(actionNames()).toEqual(actions);
      unmount();
    }
  });

  it("Send_again_says_the_earlier_link_stops_working", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(ivy);
    await user.click(await screen.findByRole("button", { name: "Send again" }));
    await noticeSays("The invitation was sent to Ivy Example again. The earlier link no longer works.");
    expect(writes(fake)).toEqual([`POST /api/admin/people/${ivy.id}/invitation`]);
    // A failed email: the invitation stands, and the page says to try later; over the limit, when.
    fake.failNextInvitationEmail();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    await noticeSays("A new invitation was made, but the email could not be sent.");
    expect(screen.getByText("Try Send again later.")).toBeInTheDocument();
    fake.spendInvitationEmails(20);
    await user.click(screen.getByRole("button", { name: "Send again" }));
    await noticeSays("The invitation was not sent.");
    expect(
      screen.getByText(/Your dealership can send up to 20 invitation emails an hour\. Try again in about \d+ minutes\./),
    ).toBeInTheDocument();
  });

  it("Withdraw_asks_first_then_says_so", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(ivy);
    await user.click(await screen.findByRole("button", { name: "Withdraw invitation" }));
    const dialog = screen.getByRole("dialog", { name: "Withdraw Ivy Example's invitation?" });
    expect(dialog).toHaveAccessibleDescription(
      "The link we emailed them stops working. They stay listed under Deactivated, and you can invite them again later.",
    );
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(within(dialog).getByRole("button", { name: "Keep the invitation" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(fake)).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Withdraw invitation" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Withdraw invitation" }));
    await noticeSays("Ivy Example's invitation is withdrawn. The link no longer works.");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(writes(fake)).toEqual([`POST /api/admin/people/${ivy.id}/deactivate`]);
    // The list is read again: the page now shows the withdrawn state and its action.
    await waitFor(() => {
      expect(detail("Status")).toBe("Invitation withdrawn. They never joined.");
    });
    expect(actionNames()).toEqual(["Invite again", "Edit"]);
  });

  it("Deactivate_asks_first_and_reactivate_brings_them_back", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(sam);
    await user.click(await screen.findByRole("button", { name: "Deactivate" }));
    const dialog = screen.getByRole("dialog", { name: "Deactivate Sam Example?" });
    expect(dialog).toHaveAccessibleDescription(
      "They can no longer sign in and are signed out within a minute. Their roles and history are kept, and you can reactivate them later.",
    );
    expect(within(dialog).getByRole("button", { name: "Keep them active" })).toBeInTheDocument();
    await user.click(within(dialog).getByRole("button", { name: "Deactivate" }));
    await noticeSays("Sam Example is deactivated. They will be signed out within a minute.");
    await waitFor(() => {
      expect(actionNames()).toEqual(["Reactivate", "Edit"]);
    });
    await user.click(screen.getByRole("button", { name: "Reactivate" }));
    await noticeSays("Sam Example is active again, with the same roles as before.");
    expect(writes(fake)).toEqual([`POST /api/admin/people/${sam.id}/deactivate`, `POST /api/admin/people/${sam.id}/reactivate`]);
  });

  it("Invite_again_for_a_withdrawn_invitation", async () => {
    const user = userEvent.setup();
    renderPerson(wren);
    await user.click(await screen.findByRole("button", { name: "Invite again" }));
    await noticeSays("Wren Example is invited again. We emailed them a new link, which works for 7 days.");
    await waitFor(() => {
      expect(actionNames()).toEqual(["Send again", "Withdraw invitation", "Edit"]);
    });
  });

  it("You_cannot_deactivate_yourself_and_your_Administrator_stays_on", async () => {
    const user = userEvent.setup();
    renderPerson(dana);
    expect(await screen.findByRole("heading", { level: 1, name: "Dana Example" })).toBeInTheDocument();
    expect(screen.getByText("You")).toBeInTheDocument();
    expect(actionNames()).toEqual(["Edit"]);
    expect(screen.getByText("You cannot deactivate yourself. Another administrator must do it.")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Edit" }));
    const box = screen.getByRole("checkbox", { name: "Administrator" });
    expect(box).toBeChecked();
    expect(box).toBeDisabled();
    expect(box).toHaveAccessibleDescription(
      "You are your dealership's only administrator, so this stays on. Make someone else an administrator first.",
    );
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("With_another_administrator_your_own_box_says_another_must_do_it", async () => {
    const user = userEvent.setup();
    const gray = activePerson(7, { displayName: "Gray Example", isAdministrator: true, stores: [] });
    renderPerson(dana, { people: [dana, gray] });
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    expect(screen.getByRole("checkbox", { name: "Administrator" })).toHaveAccessibleDescription(
      "You cannot switch off your own Administrator. Another administrator must do it.",
    );
    await user.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.getByRole("button", { name: "Edit" })).toHaveFocus();
  });

  it("The_only_active_administrators_box_is_locked_with_the_reason", async () => {
    // Not reachable through the server today (the caller is an active administrator); the page still explains it.
    const user = userEvent.setup();
    const gray = activePerson(7, { displayName: "Gray Example", isAdministrator: true, stores: [] });
    const you = activePerson(1, { displayName: "Dana Example", stores: [atStore(north, "Office")] });
    renderPerson(gray, { people: [you, gray] });
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    const box = screen.getByRole("checkbox", { name: "Administrator" });
    expect(box).toBeDisabled();
    expect(box).toHaveAccessibleDescription(
      "Gray Example is your only active administrator, so this stays on. Make someone else an administrator first.",
    );
  });

  it("Saving_an_active_persons_roles_says_they_apply_within_a_minute", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(sam);
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    expect(screen.getByRole("heading", { level: 2, name: "Edit Sam Example" })).toHaveFocus();
    expect(screen.getByText("Email address: sam.example@example.com. It cannot be changed.")).toBeInTheDocument();
    await user.click(screen.getByRole("checkbox", { name: "Sales Manager" }));
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await noticeSays("Saved. Changes to what Sam Example can do apply within a minute.");
    expect(screen.queryByRole("heading", { level: 2, name: "Edit Sam Example" })).not.toBeInTheDocument();
    expect(writes(fake)).toEqual([`PUT /api/admin/people/${sam.id}`]);
    expect(fake.people.people().find((p) => p.id === sam.id)?.stores).toEqual([atStore(north, "Salesperson", "Sales Manager")]);
    await waitFor(() => {
      expect(detail("Roles")).toBe("Salesperson and Sales Manager");
    });
  });

  it("Saving_only_a_name_or_an_invited_person_just_says_saved_and_nothing_changed_sends_nothing", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(ivy);
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await noticeSays("Nothing changed.");
    expect(writes(fake)).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Edit" }));
    await user.click(screen.getByRole("checkbox", { name: "Office" }));
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await noticeSays("Saved.");
    expect(writes(fake)).toEqual([`PUT /api/admin/people/${ivy.id}`]);
  });

  it("The_form_checks_the_name_and_that_something_is_assigned", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(sam);
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await user.clear(screen.getByRole("textbox", { name: /^Name/ }));
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    expect(screen.getByRole("textbox", { name: /^Name/ })).toHaveFocus();
    expect(screen.getByText("Enter a name.")).toBeInTheDocument();
    await user.type(screen.getByRole("textbox", { name: /^Name/ }), "Sam Example");
    await user.click(screen.getByRole("checkbox", { name: "Salesperson" }));
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    expect(screen.getByText("Make them an administrator or choose at least one role.")).toBeInTheDocument();
    expect(writes(fake)).toEqual([]);
  });

  it("Server_refusals_are_explained", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(sam);
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await user.click(screen.getByRole("checkbox", { name: "Administrator" }));
    fake.refuseNextPeopleWrite(409, "last-administrator", "Your dealership needs at least one active administrator.");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Your changes were not saved.");
    expect(alert).toHaveTextContent(
      "Your dealership needs at least one active administrator, so nothing was changed. Make someone else an administrator first.",
    );
    fake.refuseNextPeopleWrite(409, "cannot-change-yourself", "You cannot do this to yourself.");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent(
        "You cannot switch off your own Administrator. Another administrator must do it.",
      );
    });
    await user.click(screen.getByRole("button", { name: "Cancel" }));
    fake.refuseNextPeopleWrite(409, "cannot-change-yourself", "You cannot do this to yourself.");
    await user.click(screen.getByRole("button", { name: "Deactivate" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Deactivate" }));
    await noticeSays("This was not done.");
    expect(screen.getByText("You cannot deactivate yourself. Another administrator must do it.")).toBeInTheDocument();
    fake.refuseNextPeopleWrite(409, "last-administrator", "Your dealership needs at least one active administrator.");
    await user.click(screen.getByRole("button", { name: "Deactivate" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Deactivate" }));
    await waitFor(() => {
      expect(screen.getByText(/Your dealership needs at least one active administrator, so nothing was changed\./)).toBeInTheDocument();
    });
    expect(fake.people.people().find((p) => p.id === sam.id)?.state).toBe("Active");
  });

  it("Reactivating_someone_who_never_joined_says_to_invite_again", async () => {
    const user = userEvent.setup();
    const { fake } = renderPerson(finn);
    await screen.findByRole("button", { name: "Reactivate" });
    // Someone else withdrew and... the stored person never joined after all: the server says so.
    fake.people.updatePerson(finn.id, { invitationWithdrawn: true });
    await user.click(screen.getByRole("button", { name: "Reactivate" }));
    await noticeSays("This was not done.");
    expect(screen.getByText("Finn Example never joined, so they cannot be reactivated. Use Invite again instead.")).toBeInTheDocument();
  });

  it("A_change_made_elsewhere_while_editing_holds_Save_until_Reload", async () => {
    const user = userEvent.setup();
    const { fake, queryClient } = renderPerson(sam);
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await user.click(screen.getByRole("checkbox", { name: "Technician" }));
    fake.people.updatePerson(sam.id, { displayName: "Samuel Example" });
    await queryClient.refetchQueries({ type: "active" });
    // Said once by the form's polite announcer, and shown in the warning.
    const said = await screen.findAllByText("Samuel Example was changed while you were editing.");
    expect(said).toHaveLength(2);
    const warning = said.find((el) => el.closest("[tabindex='-1']") !== null);
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    expect(warning?.closest("[tabindex='-1']")).toHaveFocus();
    expect(writes(fake)).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Reload" }));
    expect(screen.queryByText("Samuel Example was changed while you were editing.")).not.toBeInTheDocument();
    expect(screen.getByRole("textbox", { name: /^Name/ })).toHaveValue("Samuel Example");
    expect(screen.getByRole("checkbox", { name: "Technician" })).not.toBeChecked();
    expect(screen.getByRole("heading", { level: 2, name: "Edit Samuel Example" })).toHaveFocus();
  });

  it("An_unknown_id_is_not_found", async () => {
    renderPerson(fakePersonId(99));
    expect(await screen.findByRole("heading", { level: 1, name: "Person not found" })).toBeInTheDocument();
    expect(screen.getByText("No one at your dealership is at this address.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Back to People" })).toHaveAttribute("href", "/admin/people");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Several_stores_are_listed_by_name", async () => {
    const south = fakeRooftopId(2);
    const two = activePerson(8, {
      displayName: "Tess Example",
      stores: [atStore(north, "Technician"), { rooftopId: south, roleIds: [roleId("Office"), fakePersonId(77)] }],
    });
    renderPerson(two, {
      people: [dana, two],
      rooftops: [
        { rooftopId: north, name: "Example North Store" },
        { rooftopId: south, name: "Example South Store" },
      ],
    });
    await screen.findByRole("heading", { level: 1, name: "Tess Example" });
    expect(detail("Roles")).toBe("Example North Store: TechnicianExample South Store: Office and 1 other role");
  });

  it("Viewing_as_the_dealer_is_read_only", async () => {
    const { fake } = renderPerson(ivy, { mode: "viewAs" });
    expect(await screen.findByRole("heading", { level: 1, name: "Ivy Example" })).toBeInTheDocument();
    expect(screen.getByText("While staff are viewing as you, people can't be changed here.")).toBeInTheDocument();
    expect(screen.queryAllByRole("button")).toEqual([]);
    expect(button("Edit")).toBeNull();
    expect(screen.getByRole("link", { name: "People" })).toHaveAttribute("href", `/view-as/${peopleTenantId}/people`);
    expect(fake.requests.every((r) => r.method === "GET" && r.impersonated)).toBe(true);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Viewing_as_the_dealer_an_active_colleague_has_no_Reset_two_factor", async () => {
    const { fake } = renderPerson(sam, { mode: "viewAs" });
    expect(await screen.findByRole("heading", { level: 1, name: "Sam Example" })).toBeInTheDocument();
    expect(screen.getByText("While staff are viewing as you, people can't be changed here.")).toBeInTheDocument();
    expect(screen.queryAllByRole("button")).toEqual([]);
    expect(fake.requests.every((r) => r.method === "GET")).toBe(true);
  });

  it("Both_pages_are_in_the_area_under_People", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser", admin: true, session: "full" }).handlers);
    server.use(
      ...fakeAdminServer({ tenantId: peopleTenantId, caller: "dealerAdmin", people: fakePeople({ people: [dana, sam] }) }).handlers,
    );
    const table = withRouteElement(
      routes,
      paths.admin.overview,
      <RequireDealerAdmin>
        <DealerAdminProvider>
          <AdminShell today={new Date(2026, 11, 13, 9, 30)} />
        </DealerAdminProvider>
      </RequireDealerAdmin>,
    );
    const user = userEvent.setup();
    const app = renderApp(paths.admin.person(sam.id), undefined, { routes: table });
    expect(await screen.findByRole("heading", { level: 1, name: "Sam Example" })).toBeInTheDocument();
    const menu = screen.getByRole("navigation", { name: "Main menu" });
    // Inside People, not People itself: "true", as for every page within a menu entry.
    expect(within(menu).getByRole("link", { name: "People" })).toHaveAttribute("aria-current", "true");
    // Exactly one h1: the shell adds none for a page outside the menu.
    expect(screen.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    await user.click(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "People" }));
    await user.click(await screen.findByRole("link", { name: "Invite a person" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Invite a person" })).toBeInTheDocument();
    expect(app.location()).toBe(paths.admin.invitePerson);
    expect(screen.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Finds_the_person_whatever_the_letter_case_of_the_id_in_the_address", async () => {
    // Final review C5, dealer mode: the id is matched without regard to case.
    renderPerson(sam.id.toUpperCase());
    expect(await screen.findByRole("heading", { level: 1, name: "Sam Example" })).toBeInTheDocument();
    expect(actionNames()).toEqual(["Edit", "Reset two-factor", "Deactivate"]);
    expect(screen.queryByText("No one at your dealership is at this address.")).not.toBeInTheDocument();
  });

  it("Withdraw_on_someone_who_joined_meanwhile_says_they_are_now_deactivated", async () => {
    // Final review C1: Ivy accepts between the page's read and the click; the server then deactivates her instead of withdrawing.
    const user = userEvent.setup();
    const { fake } = renderPerson(ivy);
    await user.click(await screen.findByRole("button", { name: "Withdraw invitation" }));
    fake.people.updatePerson(ivy.id, { state: "Active", invitationExpiresAt: null });
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Withdraw invitation" }));
    await noticeSays("Ivy Example had already joined, so they are now deactivated. They will be signed out within a minute.");
    expect(screen.queryByText("Ivy Example's invitation is withdrawn. The link no longer works.")).not.toBeInTheDocument();
    expect(writes(fake)).toEqual([`POST /api/admin/people/${ivy.id}/deactivate`]);
    expect(detail("Status")).toBe("Deactivated");
  });

  it("Cancelling_a_confirmation_returns_focus_to_its_button_not_to_an_older_notice", async () => {
    // Final review C3.
    const user = userEvent.setup();
    renderPerson(ivy);
    await user.click(await screen.findByRole("button", { name: "Send again" }));
    await noticeSays("The invitation was sent to Ivy Example again. The earlier link no longer works.");

    await user.click(screen.getByRole("button", { name: "Withdraw invitation" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Keep the invitation" }));
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Withdraw invitation" })).toHaveFocus();
    });
    // Escape cancels too.
    await user.click(screen.getByRole("button", { name: "Withdraw invitation" }));
    await user.keyboard("{Escape}");
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Withdraw invitation" })).toHaveFocus();
    });
    // When the action runs, the notice saying what it did takes focus.
    await user.click(screen.getByRole("button", { name: "Withdraw invitation" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Withdraw invitation" }));
    await noticeSays("Ivy Example's invitation is withdrawn. The link no longer works.");
  });

  it("Cancelling_Deactivate_returns_focus_to_Deactivate", async () => {
    const user = userEvent.setup();
    renderPerson(sam);
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await noticeSays("Nothing changed.");
    await user.click(screen.getByRole("button", { name: "Deactivate" }));
    await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Keep them active" }));
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Deactivate" })).toHaveFocus();
    });
  });

  describe("Reset two-factor", () => {
    const resetBody =
      "Their authenticator app and recovery codes stop working, and they are signed out everywhere within a minute. Their password does not change. The next time they sign in, they set up their authenticator app again and save new recovery codes. We email them to tell them. Do this only when you are sure it is really them asking.";
    const resetPath = `POST /api/admin/people/${sam.id}/two-factor-reset`;

    async function confirmReset(user: ReturnType<typeof userEvent.setup>) {
      await user.click(await screen.findByRole("button", { name: "Reset two-factor" }));
      await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Reset two-factor" }));
    }

    it("Is_offered_only_for_an_active_colleague", async () => {
      // Yourself, invited, withdrawn and deactivated (even one who joined, whom the server could reset): not offered.
      for (const person of [dana, ivy, old, wren, finn]) {
        const { unmount } = renderPerson(person);
        await screen.findByRole("heading", { level: 1, name: person.displayName });
        expect(actionNames()).not.toContain("Reset two-factor");
        unmount();
      }
      renderPerson(sam);
      await screen.findByRole("heading", { level: 1, name: "Sam Example" });
      expect(actionNames()).toContain("Reset two-factor");
    });

    it("Asks_first_then_says_what_happened", async () => {
      const user = userEvent.setup();
      const { fake } = renderPerson(sam);
      await user.click(await screen.findByRole("button", { name: "Reset two-factor" }));
      const dialog = screen.getByRole("dialog", { name: "Reset Sam Example's two-factor?" });
      expect(dialog).toHaveAccessibleDescription(resetBody);
      expect(await axe(document.body)).toHaveNoViolations();
      await user.click(within(dialog).getByRole("button", { name: "Keep their two-factor" }));
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(writes(fake)).toEqual([]);
      await user.click(screen.getByRole("button", { name: "Reset two-factor" }));
      await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Reset two-factor" }));
      await noticeSays("Sam Example's two-factor is reset. They will be signed out within a minute.");
      expect(screen.getByText("We emailed them to say so. The next time they sign in, they set up their authenticator app again.")).toBeInTheDocument();
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(writes(fake)).toEqual([resetPath]);
      expect(fake.twoFactorResets()).toEqual([sam.id]);
      // Nothing about them changes on the page: still active, with the same actions.
      expect(detail("Status")).toBe("Active");
      expect(actionNames()).toEqual(["Edit", "Reset two-factor", "Deactivate"]);
    });

    it("Says_when_the_email_could_not_be_sent_and_the_reset_stands", async () => {
      const user = userEvent.setup();
      const { fake } = renderPerson(sam);
      fake.failNextSecurityNotice();
      await confirmReset(user);
      await noticeSays("Sam Example's two-factor is reset, but the email to tell them could not be sent.");
      // A warning (the reset stands), not a problem and not a plain success: read out as "Warning:", politely.
      const banner = screen.getByText("Sam Example's two-factor is reset, but the email to tell them could not be sent.").closest("[role]");
      expect(banner).toHaveAttribute("role", "status");
      expect(banner).toHaveTextContent(/^Warning: Sam Example's two-factor is reset/);
      expect(
        screen.getByText("Let them know yourself. The next time they sign in, they set up their authenticator app again."),
      ).toBeInTheDocument();
      expect(screen.queryByText(/We emailed them/)).not.toBeInTheDocument();
      expect(fake.twoFactorResets()).toEqual([sam.id]);
    });

    it("Each_refusal_is_explained", async () => {
      const user = userEvent.setup();
      const { fake } = renderPerson(sam);
      const refusedWith = async (line: string | RegExp) => {
        await confirmReset(user);
        await noticeSays("This was not done.");
        expect(screen.getByText(line)).toBeInTheDocument();
      };
      fake.refuseNextPeopleWrite(409, "cannot-change-yourself", "You cannot do this to yourself.");
      await refusedWith("You cannot reset your own two-factor. Another administrator or DealerDynamo support can do it.");
      fake.refuseNextPeopleWrite(403, "forbidden", "You are no longer an administrator of this dealership.");
      await refusedWith("Only your dealership's administrators can change people. Nothing was changed.");
      fake.refuseNextPeopleWrite(404, "not-found", "The person was not found.");
      await refusedWith("This person is no longer listed. Nothing was changed.");
      fake.refuseNextPeopleWrite(503, "service-unavailable", "Another change to your people is in progress.");
      await refusedWith("Someone else is changing your people right now. Nothing was changed. Try again in a moment.");
      fake.spendTwoFactorResets(10);
      await refusedWith("Your dealership can reset two-factor up to 10 times an hour. Try again in about 60 minutes.");
      expect(fake.twoFactorResets()).toEqual([]);
      // A server error may have been committed: it says so, under its own title.
      fake.refuseNextPeopleWrite(500, "server-error", "Something went wrong.");
      await confirmReset(user);
      await noticeSays("We could not confirm whether this was done. The page has been read again: check it before you try again.");
    });

    it("An_account_the_server_cannot_reset_says_to_contact_support", async () => {
      // Sam has joined (reset is offered only for an Active person), but the server refuses the account itself (409
      // person-not-joined: no linked account, or an operator's). "Has not joined" would contradict the page.
      const user = userEvent.setup();
      const { fake } = renderPerson(sam);
      fake.refuseNextPeopleWrite(409, "person-not-joined", "This person has not joined yet.");
      await confirmReset(user);
      await noticeSays("This was not done.");
      expect(screen.getByText("Sam Example's two-factor could not be reset. Contact DealerDynamo support.")).toBeInTheDocument();
      expect(screen.queryByText(/not joined/)).not.toBeInTheDocument();
      expect(fake.twoFactorResets()).toEqual([]);
    });

    it("Sends_once_however_often_it_is_confirmed", async () => {
      const user = userEvent.setup();
      const { fake } = renderPerson(sam);
      await user.click(await screen.findByRole("button", { name: "Reset two-factor" }));
      const confirm = within(screen.getByRole("dialog")).getByRole("button", { name: "Reset two-factor" });
      // Twice before the busy state has rendered.
      fireEvent.click(confirm);
      fireEvent.click(confirm);
      await noticeSays("Sam Example's two-factor is reset. They will be signed out within a minute.");
      expect(writes(fake)).toEqual([resetPath]);
      expect(fake.twoFactorResets()).toEqual([sam.id]);
    });

    it("Cancelling_returns_focus_to_Reset_two_factor_not_to_an_older_notice", async () => {
      const user = userEvent.setup();
      renderPerson(sam);
      await confirmReset(user);
      await noticeSays("Sam Example's two-factor is reset. They will be signed out within a minute.");
      await user.click(screen.getByRole("button", { name: "Reset two-factor" }));
      await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Keep their two-factor" }));
      await waitFor(() => {
        expect(screen.getByRole("button", { name: "Reset two-factor" })).toHaveFocus();
      });
      await user.click(screen.getByRole("button", { name: "Reset two-factor" }));
      await user.keyboard("{Escape}");
      await waitFor(() => {
        expect(screen.getByRole("button", { name: "Reset two-factor" })).toHaveFocus();
      });
    });
  });

  describe("an answer that comes after the page was left", () => {
    /** Answers `method path` with `answer` once released; `arrived` resolves when the request is in. */
    function gated(method: "post" | "put", path: string, answer: () => Response) {
      let release: () => void = () => undefined;
      let arrive: () => void = () => undefined;
      const released = new Promise<void>((resolve) => {
        release = resolve;
      });
      const arrived = new Promise<void>((resolve) => {
        arrive = resolve;
      });
      const handler: HttpHandler = http[method](path, async () => {
        arrive();
        await released;
        return answer();
      });
      return { handler, arrived, release };
    }
    /** Leaves for the list by the breadcrumb (a plain click: an open dialog makes the rest of the page inert to the pointer). */
    const leave = () => {
      fireEvent.click(screen.getByRole("link", { name: "People", hidden: true }));
    };
    /** A toast says `text` (shown, and announced by the toast region). */
    const toastSays = async (text: string) => {
      expect((await screen.findAllByText(text)).length).toBeGreaterThan(0);
    };
    const unknown = "We could not confirm whether your change to Sam Example was made. Check People before you try again.";
    const refused = "Your change to Sam Example was not made.";

    async function deactivateThenLeave(answer: () => Response) {
      const user = userEvent.setup();
      const gate = gated("post", "/api/admin/people/:id/deactivate", answer);
      renderPerson(sam, { before: [gate.handler] });
      await user.click(await screen.findByRole("button", { name: "Deactivate" }));
      await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Deactivate" }));
      await gate.arrived;
      leave();
      await screen.findByRole("heading", { level: 2, name: /^Active/ });
      gate.release();
    }

    it("No_answer_says_it_could_not_be_confirmed", async () => {
      await deactivateThenLeave(() => HttpResponse.error());
      await toastSays(unknown);
      expect(screen.queryByText(refused)).not.toBeInTheDocument();
    });

    it("A_server_error_says_it_could_not_be_confirmed", async () => {
      await deactivateThenLeave(() => problemResponse(500, "server-error", "Something went wrong."));
      await toastSays(unknown);
    });

    it("A_busy_lock_says_the_change_was_not_made", async () => {
      // Final review C4: the server's only 503 here is the People lock (or three deadlocks), both rolled back.
      await deactivateThenLeave(() => problemResponse(503, "service-unavailable", "Another change to your people is in progress."));
      await toastSays(refused);
      expect(screen.queryByText(unknown)).not.toBeInTheDocument();
    });

    it("A_refusal_says_the_change_was_not_made", async () => {
      await deactivateThenLeave(() =>
        problemResponse(409, "last-administrator", "Your dealership needs at least one active administrator."),
      );
      await toastSays(refused);
    });

    it("A_failed_email_says_a_new_invitation_was_made", async () => {
      const user = userEvent.setup();
      const gate = gated("post", "/api/admin/people/:id/invitation", () =>
        problemResponse(502, "invite-email-failed", "The invitation email could not be sent."),
      );
      renderPerson(ivy, { before: [gate.handler] });
      await user.click(await screen.findByRole("button", { name: "Send again" }));
      await gate.arrived;
      leave();
      gate.release();
      await toastSays("A new invitation was made for Ivy Example, but the email could not be sent. Open People to send it again.");
    });

    async function resetThenLeave(answer: () => Response) {
      const user = userEvent.setup();
      const gate = gated("post", "/api/admin/people/:id/two-factor-reset", answer);
      renderPerson(sam, { before: [gate.handler] });
      await user.click(await screen.findByRole("button", { name: "Reset two-factor" }));
      await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Reset two-factor" }));
      await gate.arrived;
      leave();
      await screen.findByRole("heading", { level: 2, name: /^Active/ });
      gate.release();
    }
    /** The tone of the toast showing `text` (the toast region's announcement of it carries none). */
    const toneOf = async (text: string) =>
      (await screen.findAllByText(text)).map((el) => el.closest("[data-tone]")?.getAttribute("data-tone")).find((tone) => tone != null);

    it("A_reset_says_it_is_done", async () => {
      await resetThenLeave(() => HttpResponse.json({ noticeSent: true }));
      expect(await toneOf("Sam Example's two-factor is reset.")).toBe("neutral");
    });

    it("A_reset_whose_email_failed_says_so_as_a_warning", async () => {
      await resetThenLeave(() => HttpResponse.json({ noticeSent: false }));
      expect(await toneOf("Sam Example's two-factor is reset, but the email to tell them could not be sent.")).toBe("warn");
    });

    it("A_reset_without_an_answer_says_it_could_not_be_confirmed", async () => {
      await resetThenLeave(() => HttpResponse.error());
      await toastSays(unknown);
    });

    it("A_refused_reset_says_the_change_was_not_made", async () => {
      await resetThenLeave(() => problemResponse(429, "rate-limited", "Too many two-factor resets. Try again later."));
      await toastSays(refused);
    });

    it("A_reset_with_a_busy_lock_says_the_change_was_not_made", async () => {
      await resetThenLeave(() => problemResponse(503, "service-unavailable", "Another change to your people is in progress."));
      await toastSays(refused);
      expect(screen.queryByText(unknown)).not.toBeInTheDocument();
    });

    async function saveThenLeave(answer: () => Response) {
      const user = userEvent.setup();
      const gate = gated("put", "/api/admin/people/:id", answer);
      renderPerson(sam, { before: [gate.handler] });
      await user.click(await screen.findByRole("button", { name: "Edit" }));
      await user.click(screen.getByRole("checkbox", { name: "Office" }));
      await user.click(screen.getByRole("button", { name: "Save changes" }));
      await gate.arrived;
      leave();
      await screen.findByRole("heading", { level: 2, name: /^Active/ });
      gate.release();
    }

    it("A_save_without_an_answer_says_it_could_not_be_confirmed", async () => {
      await saveThenLeave(() => HttpResponse.error());
      await toastSays(unknown);
    });

    it("A_save_with_a_server_error_says_it_could_not_be_confirmed", async () => {
      // Even a 502 from a save is unknown: only an invitation's 502 says a new one was made.
      await saveThenLeave(() => problemResponse(502, "invite-email-failed", "The invitation email could not be sent."));
      await toastSays(unknown);
    });

    it("A_refused_save_says_the_change_was_not_made", async () => {
      await saveThenLeave(() => problemResponse(409, "cannot-change-yourself", "You cannot do this to yourself."));
      await toastSays(refused);
    });
  });

  it("Saving_leaves_roles_the_options_do_not_list_out_of_the_request", async () => {
    // Kill K2: the server keeps a role it does not offer; the form must not send it back (it would be refused as unknown).
    const user = userEvent.setup();
    const custom = "00000000-0000-4000-8000-0000000ef0ff";
    const held = activePerson(9, { displayName: "Kit Example", stores: [{ rooftopId: north, roleIds: [roleId("Salesperson"), custom] }] });
    const bodies: unknown[] = [];
    const spy = http.put("/api/admin/people/:id", async ({ request }) => {
      bodies.push(await request.clone().json());
      return undefined;
    });
    const { fake } = renderPerson(held, { people: [dana, held], before: [spy] });
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    // Only the name changes: the roles go back exactly as the form holds them.
    await user.clear(screen.getByRole("textbox", { name: /^Name/ }));
    await user.type(screen.getByRole("textbox", { name: /^Name/ }), "Kit Sample");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await noticeSays("Saved.");
    expect(bodies).toEqual([
      { displayName: "Kit Sample", administrator: false, assignments: [{ rooftopId: north, roleIds: [roleId("Salesperson")] }] },
    ]);
    // The fake, as the server, keeps the role it does not offer.
    expect(fake.people.people().find((p) => p.id === held.id)?.stores).toEqual([
      { rooftopId: north, roleIds: [roleId("Salesperson"), custom] },
    ]);
  });
});
