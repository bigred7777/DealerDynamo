import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import type { FakeAdminServer } from "../../../test/fixtures/admin";
import { activePerson, defaultAdministrator, invitedPerson, roleId } from "../../../test/fixtures/people";
import { fakeRooftopId } from "../../../test/fixtures/tenants";
import { problemResponse } from "../../../test/handlers";
import { renderPeopleArea, type PeopleAreaOptions } from "../../../test/peopleArea";

const sam = activePerson(2, { displayName: "Sam Example", email: "sam.example@example.com" });
const north = { rooftopId: fakeRooftopId(1), name: "Example North Store" };
const south = { rooftopId: fakeRooftopId(2), name: "Example South Store" };

function renderInvite(options: PeopleAreaOptions = {}) {
  return renderPeopleArea((base) => base.invitePerson, { people: [defaultAdministrator, sam], ...options });
}

const writes = (fake: ReturnType<typeof renderInvite>["fake"]) => fake.requests.filter((r) => r.method !== "GET");

async function fill(
  user: ReturnType<typeof userEvent.setup>,
  { name = "Ivy Example", email = "ivy.example@example.com", roles = ["Salesperson"] } = {},
) {
  await user.type(await screen.findByRole("textbox", { name: /^Name/ }), name);
  await user.type(screen.getByRole("textbox", { name: /^Email address/ }), email);
  for (const role of roles) await user.click(screen.getByRole("checkbox", { name: role }));
}

describe("InvitePersonPage", () => {
  it("Shows_the_form_with_one_list_of_roles_for_one_store", async () => {
    renderInvite();
    expect(await screen.findByRole("heading", { level: 1, name: "Invite a person" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Breadcrumb" })).toHaveTextContent("People");
    expect(await screen.findByText("We email them a link to join your dealership. The link works for 7 days.")).toBeInTheDocument();
    expect(screen.getByRole("textbox", { name: /^Name/ })).toHaveAccessibleDescription("How your colleagues will see them.");
    expect(screen.getByRole("textbox", { name: /^Email address/ })).toHaveAccessibleDescription(
      "The address they sign in with. It cannot be changed later.",
    );
    expect(screen.getByRole("checkbox", { name: "Administrator" })).toHaveAccessibleDescription(
      "Administrators can do everything at every store and manage your dealership here, including its people.",
    );
    const roles = screen.getByRole("group", { name: "Roles" });
    expect(within(roles).getAllByRole("checkbox")).toHaveLength(9);
    expect(within(roles).getByRole("checkbox", { name: "Salesperson" })).toHaveAccessibleDescription(
      "Works with customers and leads, books appointments and writes deals.",
    );
    // No store heading with one store, and Group Admin is never a role here.
    expect(screen.queryByRole("group", { name: "Example Motors North" })).not.toBeInTheDocument();
    expect(screen.queryByRole("checkbox", { name: "Group Admin" })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Cancel" })).toHaveAttribute("href", "/admin/people");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("With_several_stores_each_store_has_its_own_list", async () => {
    const user = userEvent.setup();
    const { fake } = renderInvite({ rooftops: [south, north] });
    const all = await screen.findByRole("group", { name: "Roles at each store" });
    const northRoles = within(all).getByRole("group", { name: "Example North Store" });
    within(all).getByRole("group", { name: "Example South Store" });
    await user.type(screen.getByRole("textbox", { name: /^Name/ }), "Ivy Example");
    await user.type(screen.getByRole("textbox", { name: /^Email address/ }), "ivy.example@example.com");
    await user.click(within(northRoles).getByRole("checkbox", { name: "Technician" }));
    await user.click(screen.getByRole("checkbox", { name: "Administrator" }));
    expect(
      screen.getByText("An administrator can already do everything. Roles still apply if Administrator is switched off later."),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    await waitFor(() => {
      expect(fake.people.people()).toHaveLength(3);
    });
    expect(fake.people.people()[2]).toMatchObject({
      isAdministrator: true,
      stores: [{ rooftopId: north.rooftopId, roleIds: [roleId("Technician")] }],
    });
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Success_goes_to_the_list_with_a_notice_naming_the_person_and_sends_once", async () => {
    const user = userEvent.setup();
    const { fake, location, locationState } = renderInvite();
    const held = fake.hold("POST", "/api/admin/people");
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    await held.arrived;
    // A second press and Enter while it is under way send nothing more.
    await user.click(screen.getByRole("button", { name: /Send invitation/ }));
    await user.type(screen.getByRole("textbox", { name: /^Name/ }), "{Enter}");
    held.release();
    const notice = await screen.findByText("Ivy Example is invited. We emailed them a link to join, which works for 7 days.");
    expect(location()).toBe("/admin/people");
    expect(writes(fake)).toHaveLength(1);
    // The notice takes focus; the router state (an id only) is cleared, so a reload does not show it again.
    await waitFor(() => {
      expect(notice.closest("[tabindex='-1']")).toHaveFocus();
    });
    await waitFor(() => {
      expect(locationState()).toBeNull();
    });
    expect(screen.getByRole("link", { name: "Ivy Example" })).toBeInTheDocument();
  });

  it("Checks_the_fields_before_sending", async () => {
    const user = userEvent.setup();
    const { fake } = renderInvite();
    await user.click(await screen.findByRole("button", { name: "Send invitation" }));
    expect(screen.getByRole("textbox", { name: /^Name/ })).toHaveFocus();
    expect(screen.getByRole("textbox", { name: /^Name/ })).toHaveAccessibleDescription(expect.stringContaining("Enter a name.") as string);
    expect(screen.getByText("Enter an email address.")).toBeInTheDocument();
    expect(screen.getByText("Make them an administrator or choose at least one role.")).toBeInTheDocument();
    await user.type(screen.getByRole("textbox", { name: /^Name/ }), "Ivy Example");
    await user.type(screen.getByRole("textbox", { name: /^Email address/ }), "ivy@[[192.0.2.1]");
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    expect(screen.getByRole("textbox", { name: /^Email address/ })).toHaveFocus();
    expect(screen.getByText("Enter a valid email address, like name@example.com.")).toBeInTheDocument();
    await user.clear(screen.getByRole("textbox", { name: /^Email address/ }));
    await user.type(screen.getByRole("textbox", { name: /^Email address/ }), "ivy@example.com");
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    // Nothing assigned: focus to the first role.
    expect(screen.getByRole("checkbox", { name: "Salesperson" })).toHaveFocus();
    expect(screen.getByRole("group", { name: "Roles" })).toHaveAccessibleDescription(
      "Choose what they can do. A person can have more than one role. Error: Make them an administrator or choose at least one role.",
    );
    expect(writes(fake)).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Server_field_errors_go_on_their_fields", async () => {
    const user = userEvent.setup();
    const refused = http.post("/api/admin/people", () =>
      problemResponse(400, "validation-failed", "The request is not valid.", {
        errors: { email: "This address is too long to sign in with.", administrator: "This dealership has no administrator role." },
      }),
    );
    renderInvite({ before: [refused] });
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    expect(await screen.findByText("This address is too long to sign in with.")).toBeInTheDocument();
    expect(screen.getByRole("textbox", { name: /^Email address/ })).toHaveFocus();
    const alert = screen.getByRole("alert");
    expect(alert).toHaveTextContent("The invitation was not sent.");
    expect(alert).toHaveTextContent("This dealership has no administrator role.");
    expect(alert).toHaveTextContent("Correct the fields marked with a problem, then try again.");
    // What was typed stays.
    expect(screen.getByRole("textbox", { name: /^Name/ })).toHaveValue("Ivy Example");
  });

  it("An_address_in_use_links_to_the_person_who_has_it", async () => {
    const user = userEvent.setup();
    const { fake } = renderInvite();
    await fill(user, { email: " SAM.Example@example.com " });
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Someone at your dealership already has this address.");
    expect(alert).toHaveTextContent("Nothing was sent.");
    expect(await within(alert).findByRole("link", { name: "Open Sam Example's page" })).toHaveAttribute("href", `/admin/people/${sam.id}`);
    expect(screen.getByRole("textbox", { name: /^Email address/ })).toHaveAccessibleDescription(
      expect.stringContaining("Someone at your dealership already has this address.") as string,
    );
    expect(alert.parentElement).toHaveFocus();
    expect(fake.people.people()).toHaveLength(2);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Too_many_invitations_says_when_to_try_again", async () => {
    const user = userEvent.setup();
    const { fake } = renderInvite();
    fake.spendInvitationEmails(20);
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Too many invitations in the last hour.");
    expect(alert).toHaveTextContent("Your dealership can send up to 20 invitation emails an hour. Try again in about 60 minutes.");
    expect(alert).toHaveTextContent("Nothing was sent and no one was invited.");
  });

  it("A_busy_dealership_and_a_lost_right_are_explained", async () => {
    const user = userEvent.setup();
    const { fake } = renderInvite();
    fake.refuseNextPeopleWrite(503, "service-unavailable", "Another change to your people is in progress.");
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "Someone else is changing your people right now. Nothing was sent. Try again in a moment.",
    );
    fake.refuseNextPeopleWrite(403, "forbidden", "You are no longer an administrator of this dealership.");
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent("Only your dealership's administrators can invite people. Nothing was sent.");
    });
  });

  it("A_malformed_request_refused_without_field_errors_says_it_was_not_sent", async () => {
    // The server's rule for a body it cannot read: 400 validation-failed with no errors map. Not a field problem: the general words.
    const user = userEvent.setup();
    const { fake } = renderInvite();
    fake.refuseNextPeopleWrite(400, "validation-failed", "The request is not valid.");
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Try again. If it keeps happening, contact DealerDynamo support.");
    expect(alert).not.toHaveTextContent("Correct the fields");
    await waitFor(() => {
      expect(alert.parentElement).toHaveFocus();
    });
    expect(screen.getByRole("textbox", { name: /^Name/ })).not.toHaveAttribute("aria-invalid");
    expect(screen.getByRole("textbox", { name: /^Email address/ })).toHaveValue("ivy.example@example.com");
  });

  it("No_answer_says_it_could_not_be_confirmed_and_sending_again_is_safe", async () => {
    const user = userEvent.setup();
    let lost = true;
    const lose = http.post("/api/admin/people", () => {
      if (!lost) return undefined;
      lost = false;
      return HttpResponse.error();
    });
    renderInvite({ before: [lose] });
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("We could not confirm whether Ivy Example was invited.");
    expect(alert).toHaveTextContent("Press Send invitation again. If they were invited, we will tell you and link to their page.");
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    expect(await screen.findByText("Ivy Example is invited. We emailed them a link to join, which works for 7 days.")).toBeInTheDocument();
  });

  it("An_email_that_could_not_be_sent_offers_Send_again_on_the_list", async () => {
    const user = userEvent.setup();
    const { fake } = renderInvite();
    fake.failNextInvitationEmail();
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    const title = await screen.findByText("Ivy Example is invited, but the email could not be sent.");
    expect(screen.getByText("They cannot join until they get it.")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    // Send again fails once more, then works.
    fake.failNextInvitationEmail();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    expect(await screen.findByText("The email could not be sent again. Try again later.")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Send again" }));
    const sent = await screen.findByText("The invitation was sent to Ivy Example.");
    await waitFor(() => {
      expect(sent.closest("[tabindex='-1']")).toHaveFocus();
    });
    expect(title).not.toBeInTheDocument();
    expect(fake.requests.filter((r) => r.method === "POST").map((r) => r.path)).toEqual([
      "/api/admin/people",
      `/api/admin/people/${fake.people.people()[2]?.id ?? ""}/invitation`,
      `/api/admin/people/${fake.people.people()[2]?.id ?? ""}/invitation`,
    ]);
  });

  it("Viewing_as_the_dealer_there_is_no_form_and_nothing_is_read", async () => {
    const { fake } = renderInvite({ mode: "viewAs" });
    expect(await screen.findByRole("heading", { level: 1, name: "Invite a person" })).toBeInTheDocument();
    expect(screen.getByText("While staff are viewing as you, people can't be invited here.")).toBeInTheDocument();
    expect(screen.queryByRole("form")).not.toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
    expect(fake.requests).toEqual([]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("An_address_the_server_reads_as_an_IP_shows_the_servers_message", async () => {
    // The page lets these through (its rule is never stricter than the server); the server refuses them and says why under the field.
    const user = userEvent.setup();
    const { fake } = renderInvite();
    const box = () => screen.getByRole("textbox", { name: /^Email address/ });
    await fill(user, { email: "ivy@1234" });
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    await waitFor(() => {
      expect(box()).toHaveAccessibleDescription(expect.stringContaining("Enter a valid email address, like name@example.com.") as string);
    });
    expect(screen.getByRole("alert")).toHaveTextContent("The invitation was not sent.");
    await user.clear(box());
    await user.type(box(), "ivy@1.2.3");
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    await waitFor(() => {
      expect(fake.requests.filter((r) => r.method === "POST")).toHaveLength(2);
    });
    await waitFor(() => {
      expect(box()).toHaveAccessibleDescription(expect.stringContaining("Enter a valid email address, like name@example.com.") as string);
    });
    expect(fake.requests.filter((r) => r.method === "POST")).toHaveLength(2);
    expect(fake.people.people()).toHaveLength(2);
  });

  it("When_the_person_was_invited_but_the_answer_was_lost_sending_again_links_to_them", async () => {
    // Kill: the invitation was made, the answer never came. Sending again is refused as in use, with a link that works.
    const user = userEvent.setup();
    // The fake is made by the render below; the handler reaches it through this holder.
    const holder: { fake?: FakeAdminServer } = {};
    let lose = true;
    const madeThenLost = http.post("/api/admin/people", () => {
      const fake = holder.fake;
      if (!lose || fake === undefined) return undefined;
      lose = false;
      fake.people.setPeople([...fake.people.people(), invitedPerson(9, { displayName: "Ivy Example", email: "ivy.example@example.com" })]);
      return HttpResponse.error();
    });
    const rendered = renderInvite({ before: [madeThenLost] });
    holder.fake = rendered.fake;
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("We could not confirm whether Ivy Example was invited.");
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent("Someone at your dealership already has this address.");
    });
    const link = await within(screen.getByRole("alert")).findByRole("link", { name: "Open Ivy Example's page" });
    await user.click(link);
    expect(await screen.findByRole("heading", { level: 1, name: "Ivy Example" })).toBeInTheDocument();
    expect(rendered.location()).toBe(`/admin/people/${invitedPerson(9).id}`);
  });

  it("Send_again_on_the_notice_sends_once", async () => {
    // Kill K6: two presses before the busy state shows send one invitation.
    const user = userEvent.setup();
    const { fake } = renderInvite();
    fake.failNextInvitationEmail();
    await fill(user);
    await user.click(screen.getByRole("button", { name: "Send invitation" }));
    const again = await screen.findByRole("button", { name: "Send again" });
    const person = fake.people.people()[2]?.id ?? "";
    const held = fake.hold("POST", `/api/admin/people/${person}/invitation`);
    fireEvent.click(again);
    fireEvent.click(again);
    await held.arrived;
    held.release();
    expect(await screen.findByText("The invitation was sent to Ivy Example.")).toBeInTheDocument();
    expect(fake.requests.filter((r) => r.path.endsWith("/invitation"))).toHaveLength(1);
  });

  it("Viewing_as_the_dealer_the_list_reads_no_notice", async () => {
    const { fake, locationState } = renderPeopleArea(
      (base) => ({ pathname: base.people, state: { peopleNotice: "invitedNotSent", personId: sam.id } }),
      { mode: "viewAs", people: [defaultAdministrator, sam] },
    );
    expect(await screen.findByRole("heading", { level: 2, name: "Active (2)" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Send again" })).not.toBeInTheDocument();
    expect(screen.queryByText(/is invited/)).not.toBeInTheDocument();
    expect(screen.queryByText(/could not confirm/)).not.toBeInTheDocument();
    expect(fake.requests.every((r) => r.method === "GET")).toBe(true);
    // Not even cleared: the state is not the view's to read.
    expect(locationState()).toEqual({ peopleNotice: "invitedNotSent", personId: sam.id });
  });
});
