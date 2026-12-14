import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import type { components } from "../../api/schema";
import { paths } from "../../app/paths";
import { routes } from "../../app/routes";
import { fakeAccountServer } from "../../test/fakeAccount";
import { fakeDealer, fakeTenantId, fakeTenantList, tenantDetail, tenantSummary } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { anyDealerOnboarding } from "../../test/fixtures/onboarding";
import { CreateDealerPage } from "./CreateDealerPage";

type CreateTenantRequest = components["schemas"]["OpsCreateTenantRequest"];

const createdId = fakeTenantId(42);
const adminUserId = "00000000-0000-4000-8000-0000000000d1";

interface FakeCreateOptions {
  inviteSent?: boolean;
  /** Answer with this instead of 201. */
  respond?: () => Response | Promise<Response>;
  /** Hold every answer until `release()` is called (the save stays under way meanwhile). */
  hold?: boolean;
}

/** A fake of POST /ops/tenants that records each body it was sent (`release()` lets held answers go). */
function fakeCreate({ inviteSent = true, respond, hold = false }: FakeCreateOptions = {}) {
  const bodies: CreateTenantRequest[] = [];
  let release: () => void = () => undefined;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  server.use(
    http.post("/ops/tenants", async ({ request }) => {
      bodies.push((await request.json()) as CreateTenantRequest);
      if (hold) await gate;
      if (respond !== undefined) return respond();
      return HttpResponse.json({ tenantId: createdId, adminUserId, inviteSent }, { status: 201 });
    }),
  );
  // Not enumerable, so `expect(bodies).toEqual([...])` compares the bodies only.
  return Object.defineProperty(bodies, "release", { value: release, enumerable: false }) as CreateTenantRequest[] & { release: () => void };
}

/** A fake of POST /ops/tenants/{tenantId}/users/{userId}/invite answering each call with the next response. */
function fakeResend(...answers: (() => Response)[]) {
  const calls: string[] = [];
  server.use(
    http.post("/ops/tenants/:tenantId/users/:userId/invite", ({ params }) => {
      calls.push(`${String(params["tenantId"])}/${String(params["userId"])}`);
      const answer = answers[calls.length - 1] ?? answers.at(-1);
      return answer === undefined ? new HttpResponse(null, { status: 204 }) : answer();
    }),
  );
  return calls;
}

function renderCreate({ browserTimeZone = "America/Chicago" }: { browserTimeZone?: string } = {}) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...anyDealerOnboarding()); // the texting tab, which the new dealer's page opens on
  // The dealer's page, which opens after a successful save.
  server.use(...fakeDealer(tenantDetail({ id: createdId, name: "Lakeside Example Group", status: "Trial" })).handlers);
  const app = renderApp(paths.newDealer, undefined, {
    routes: withRouteElement(routes, paths.newDealer, <CreateDealerPage browserTimeZone={browserTimeZone} />),
  });
  return app;
}

const field = (name: string | RegExp) => screen.getByRole("textbox", { name });
const groupName = () => field(/^Dealer group name/);
const storeName = () => field(/^First store name/);
const dealerCode = () => field(/^Dealer code/);
const adminName = () => field(/^Administrator's name/);
const adminEmail = () => field(/^Administrator's email address/);
const timeZone = () => screen.getByRole("combobox", { name: /^Time zone/ });
const plan = () => screen.getByRole("combobox", { name: /^Plan/ });
const createButton = () => screen.getByRole("button", { name: "Create dealer" });

interface Typed {
  name?: string;
  rooftopName?: string;
  dealerCode?: string;
  adminDisplayName?: string;
  adminEmail?: string;
  planCode?: string;
  timeZone?: string;
}

/** Fills the form with made-up values (any can be overridden; an empty string leaves the field empty). */
async function fill(user: UserEvent, values: Typed = {}) {
  const v = {
    name: "  Lakeside Example Group  ",
    rooftopName: "Lakeside Example Autos",
    dealerCode: "lsx-01",
    adminDisplayName: "Robin Example",
    adminEmail: "robin.admin@example.com",
    planCode: "crm-web",
    ...values,
  };
  if (v.name !== "") await user.type(groupName(), v.name);
  if (v.rooftopName !== "") await user.type(storeName(), v.rooftopName);
  if (v.dealerCode !== "") await user.type(dealerCode(), v.dealerCode);
  if (v.timeZone !== undefined) await user.selectOptions(timeZone(), v.timeZone);
  if (v.planCode !== "") await user.selectOptions(plan(), v.planCode);
  if (v.adminDisplayName !== "") await user.type(adminName(), v.adminDisplayName);
  if (v.adminEmail !== "") await user.type(adminEmail(), v.adminEmail);
}

async function openForm(options?: { browserTimeZone?: string }) {
  const app = renderCreate(options);
  await screen.findByRole("heading", { level: 1, name: "New dealer" });
  return app;
}

describe("CreateDealerPage", () => {
  it("Creates_a_dealer_and_opens_it", async () => {
    const bodies = fakeCreate();
    const app = await openForm();
    const user = userEvent.setup();
    await waitFor(() => {
      expect(document.title).toBe("New dealer · DealerDynamo");
    });
    expect(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "Dealers" })).toHaveAttribute(
      "href",
      paths.dealers,
    );
    // The browser's zone (America/Chicago) picks the default, sent as the Windows id the server checks.
    expect(timeZone()).toHaveValue("Central Standard Time");
    expect(within(timeZone()).getByRole("option", { selected: true })).toHaveTextContent("Central Time (Chicago, Winnipeg)");
    // The default is the staff member's own zone, and the help says so.
    expect(timeZone()).toHaveAccessibleDescription(
      "Starts on your own time zone. Change it to the dealer's local time if it is different. It is used for things like when messages may be sent.",
    );
    expect(await axe(document.body)).toHaveNoViolations();

    // A dealer list already in the cache must be refetched once the dealer exists.
    app.queryClient.setQueryData(["tenants", "list", { skip: 0, take: 50 }], { total: 0, items: [], skip: 0 });

    await fill(user);
    await user.click(createButton());

    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(createdId));
    });
    expect(app.locations).toContain(paths.dealer(createdId));
    // Trimmed, nothing else changed (the dealer code keeps its case).
    expect(bodies).toEqual([
      {
        name: "Lakeside Example Group",
        rooftopName: "Lakeside Example Autos",
        dealerCode: "lsx-01",
        timeZone: "Central Standard Time",
        planCode: "crm-web",
        adminDisplayName: "Robin Example",
        adminEmail: "robin.admin@example.com",
      },
    ]);
    expect(app.queryClient.getQueryState(["tenants", "list", { skip: 0, take: 50 }])?.isInvalidated).toBe(true);
    // The invitation was sent: no banner, and nothing carried in the router state.
    expect(screen.queryByText(/invitation email could not be sent/)).not.toBeInTheDocument();
    expect(app.locationState()).toBeNull();
    // The administrator's name and email are not kept in the mutation cache once the page has moved on.
    await waitFor(() => {
      expect(app.queryClient.getMutationCache().getAll()).toHaveLength(0);
    });
  });

  it("Server_field_errors_land_on_fields", async () => {
    fakeCreate({
      respond: () =>
        problemResponse(400, "validation-failed", "The request is not valid.", {
          errors: { DealerCode: "Use letters and numbers only.", "admin.email": ["Not an address we can send to."], somethingElse: "Odd." },
        }),
    });
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());

    expect(await screen.findByText("Use letters and numbers only.")).toBeInTheDocument();
    expect(dealerCode()).toHaveAttribute("aria-invalid", "true");
    expect(dealerCode()).toHaveAccessibleDescription(expect.stringContaining("Use letters and numbers only.") as string);
    expect(adminEmail()).toHaveAttribute("aria-invalid", "true");
    expect(adminEmail()).toHaveAccessibleDescription(expect.stringContaining("Not an address we can send to.") as string);
    // A key that names no field is not dropped: it goes in the banner, as the server wrote it.
    const banner = screen.getByRole("alert");
    expect(banner).toHaveTextContent("The dealer was not created.");
    expect(banner).toHaveTextContent("Odd.");
    // Focus goes to the first field with an error; what was typed stays.
    await waitFor(() => {
      expect(dealerCode()).toHaveFocus();
    });
    expect(groupName()).toHaveValue("  Lakeside Example Group  ");
    expect(adminEmail()).toHaveValue("robin.admin@example.com");
    expect(await axe(document.body)).toHaveNoViolations();

    // A field in error is checked again as it changes; a server error clears when the person edits the field.
    await user.type(dealerCode(), "2");
    await waitFor(() => {
      expect(dealerCode()).not.toHaveAttribute("aria-invalid", "true");
    });
  });

  it("shows a validation refusal without field errors in the banner in plain words, keeps the input and focuses the banner", async () => {
    fakeCreate({ respond: () => problemResponse(400, "validation-failed", "The request is not valid.", { detail: "Unknown plan." }) });
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());

    const banner = await screen.findByRole("alert");
    expect(banner).toHaveTextContent("The dealer was not created.");
    expect(banner).toHaveTextContent("The plan was not accepted. Choose a plan from the list and try again.");
    expect(banner).not.toHaveTextContent("Unknown plan.");
    await waitFor(() => {
      expect(banner.closest("[tabindex='-1']")).toHaveFocus();
    });
    expect(groupName()).toHaveValue("  Lakeside Example Group  ");
    expect(plan()).toHaveValue("crm-web");
    expect(app.location()).toBe(paths.newDealer);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("a network failure says nothing was confirmed, keeps the input and does not retry", async () => {
    const bodies = fakeCreate({ respond: () => HttpResponse.error() });
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());

    const banner = await screen.findByRole("alert");
    expect(banner).toHaveTextContent("We could not confirm whether the dealer was created.");
    expect(banner).toHaveTextContent("Check the dealer list for \u201cLakeside Example Group\u201d before you try again");
    // The list opens in a new tab, so what was typed stays here; it is searched for the dealer group name.
    const listLink = within(banner).getByRole("link", { name: "Open the dealer list (opens in a new tab)" });
    expect(listLink).toHaveAttribute("href", "/dealers?q=Lakeside+Example+Group");
    expect(listLink).toHaveAttribute("target", "_blank");
    expect(listLink).toHaveAttribute("rel", "noopener");
    expect(groupName()).toHaveValue("  Lakeside Example Group  ");
    expect(bodies).toHaveLength(1);
    await waitFor(() => {
      expect(banner.closest("[tabindex='-1']")).toHaveFocus();
    });
    expect(createButton()).not.toHaveAttribute("aria-disabled");
  });

  it("a server error (500) is treated like a network failure", async () => {
    const bodies = fakeCreate({ respond: () => problemResponse(500, "internal", "Internal error") });
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    expect(await screen.findByRole("alert")).toHaveTextContent("We could not confirm whether the dealer was created.");
    expect(bodies).toHaveLength(1);
  });

  // ---- final review D-I2: pressing again after a lost response ----

  /** A first press whose answer is lost, then the dealer list as the server has it now (`existing` names in it). */
  async function lostThenList(existing: string[]) {
    let answer: () => Response = () => HttpResponse.error();
    const bodies = fakeCreate({ respond: () => answer() });
    const list = fakeTenantList(existing.map((name, index) => tenantSummary({ id: fakeTenantId(70 + index), name })));
    await openForm();
    server.use(list.handler);
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    expect(await screen.findByRole("alert")).toHaveTextContent("We could not confirm whether the dealer was created.");
    answer = () => HttpResponse.json({ tenantId: createdId, adminUserId, inviteSent: true }, { status: 201 });
    return { bodies, list, user };
  }

  it("After_a_lost_response_pressing_again_sends_nothing_when_the_dealer_exists", async () => {
    const { bodies, list, user } = await lostThenList(["lakeside example group", "Lakeside Example Group Two"]);
    await user.click(createButton());
    const banner = await screen.findByRole("alert");
    expect(banner).toHaveTextContent("A dealer named \u201clakeside example group\u201d already exists.");
    expect(banner).toHaveTextContent("Nothing was sent this time.");
    expect(within(banner).getByRole("link", { name: "Open lakeside example group (opens in a new tab)" })).toHaveAttribute("href", paths.dealer(fakeTenantId(70)));
    expect(bodies).toHaveLength(1);
    const query = list.requests.at(-1);
    expect(query?.get("search")).toBe("Lakeside Example Group");
    expect(query?.get("includeClosed")).toBe("true");
    expect(query?.get("take")).toBe("100");
    await waitFor(() => {
      expect(banner.closest("[tabindex='-1']")).toHaveFocus();
    });
    expect(await axe(document.body)).toHaveNoViolations();
    // Pressing again without the tick still sends nothing.
    await user.click(createButton());
    await waitFor(() => {
      expect(list.requests.length).toBeGreaterThanOrEqual(2);
    });
    expect(await screen.findByRole("alert")).toHaveTextContent("already exists");
    expect(bodies).toHaveLength(1);
  });

  it("After_a_lost_response_the_tick_lets_one_more_dealer_with_the_name_through", async () => {
    const { bodies, user } = await lostThenList(["Lakeside Example Group"]);
    await user.click(createButton());
    await screen.findByText("A dealer named \u201cLakeside Example Group\u201d already exists.");
    await user.click(screen.getByRole("checkbox", { name: "Create another dealer with this name" }));
    await user.click(createButton());
    expect(await screen.findByRole("heading", { level: 1, name: "Lakeside Example Group" })).toBeInTheDocument();
    expect(bodies).toHaveLength(2);
  });

  it("After_a_lost_response_a_name_not_in_the_list_is_sent", async () => {
    const { bodies, user } = await lostThenList(["Another Example Group"]);
    await user.click(createButton());
    expect(await screen.findByRole("heading", { level: 1, name: "Lakeside Example Group" })).toBeInTheDocument();
    expect(bodies).toHaveLength(2);
  });

  it.each<[string, () => Response]>([
    ["a failed read", () => HttpResponse.error()],
    ["a list cut short", () => HttpResponse.json({ total: 150, items: [] })],
  ])("After_a_lost_response_a_check_that_cannot_tell_sends_nothing: %s", async (_case, answer) => {
    const { bodies, user } = await lostThenList([]);
    server.use(http.get("/ops/tenants", answer));
    await user.click(createButton());
    const banner = await screen.findByRole("alert");
    expect(banner).toHaveTextContent("We could not check whether a dealer named \u201cLakeside Example Group\u201d already exists.");
    expect(banner).toHaveTextContent("Nothing was sent.");
    expect(screen.queryByRole("checkbox", { name: "Create another dealer with this name" })).not.toBeInTheDocument();
    expect(bodies).toHaveLength(1);
  });

  it("Invite_failure_offers_resend", async () => {
    fakeCreate({ inviteSent: false });
    const calls = fakeResend(() => new HttpResponse(null, { status: 204 }));
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());

    const banner = await screen.findByText(/The dealer was created but the invitation email could not be sent/);
    expect(app.location()).toBe(paths.dealerTexting(createdId));
    // Read once and cleared, so a reload does not show it again.
    await waitFor(() => {
      expect(app.locationState()).toBeNull();
    });
    // As it arrived, the state held the flag and the two ids, nothing else (no name, no address).
    const arrived = app.states[app.locations.indexOf(paths.dealer(createdId))];
    expect(arrived).toStrictEqual({ inviteFailed: true, tenantId: createdId, adminUserId });
    // An alert, so it is heard as the page opens.
    expect(screen.getByRole("alert")).toHaveTextContent(/invitation email could not be sent/);
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(screen.getByRole("button", { name: "Send again" }));
    expect(await within(await screen.findByRole("region", { name: "Notifications" })).findByText("Invitation sent.")).toBeInTheDocument();
    expect(calls).toEqual([`${createdId}/${adminUserId}`]);
    await waitFor(() => {
      expect(banner).not.toBeInTheDocument();
    });
    // The button the person pressed is gone: focus goes to the page heading.
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
    });
  });

  it("Send_again_pressed_twice_sends_one_invitation", async () => {
    // Final review D-m10.
    fakeCreate({ inviteSent: false });
    const calls = fakeResend(() => new HttpResponse(null, { status: 204 }));
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await screen.findByText(/The dealer was created but the invitation email could not be sent/);
    // Two presses before the busy state has rendered.
    const send = screen.getByRole("button", { name: "Send again" });
    act(() => {
      send.click();
      send.click();
    });
    expect(await within(await screen.findByRole("region", { name: "Notifications" })).findByText("Invitation sent.")).toBeInTheDocument();
    expect(calls).toEqual([`${createdId}/${adminUserId}`]);
  });

  it("an invitation that fails again keeps the banner and Send again", async () => {
    fakeCreate({ inviteSent: false });
    const calls = fakeResend(
      () => problemResponse(502, "invite-email-failed", "The invite email could not be sent.", { detail: "The invite was created; re-send it later." }),
      () => new HttpResponse(null, { status: 204 }),
    );
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await user.click(await screen.findByRole("button", { name: "Send again" }));

    expect(await screen.findByText(/A new invitation was made, but the email could not be sent again/)).toBeInTheDocument();
    expect(screen.getByText(/The dealer was created but the invitation email could not be sent/)).toBeInTheDocument();
    const again = screen.getByRole("button", { name: "Send again" });
    expect(again).not.toHaveAttribute("aria-disabled");
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(again);
    expect(await within(await screen.findByRole("region", { name: "Notifications" })).findByText("Invitation sent.")).toBeInTheDocument();
    expect(calls).toHaveLength(2);
  });

  it("an invitation that is no longer waiting removes Send again", async () => {
    fakeCreate({ inviteSent: false });
    fakeResend(() => problemResponse(409, "conflict", "The user is not awaiting an invite."));
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await user.click(await screen.findByRole("button", { name: "Send again" }));

    expect(await screen.findByText(/The invitation is no longer waiting to be accepted/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Send again" })).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Send_again_for_a_dealer_closed_meanwhile_says_so_and_the_page_turns_read_only", async () => {
    fakeCreate({ inviteSent: false });
    fakeResend(() => problemResponse(409, "tenant-closed", "The tenant is closed.", { detail: "A closed dealership can only be viewed, never changed." }));
    await openForm();
    let closed = false;
    server.use(
      http.get("/ops/tenants/:tenantId", () =>
        closed ? HttpResponse.json(tenantDetail({ id: createdId, name: "Lakeside Example Group", status: "Closed" })) : undefined,
      ),
    );
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    const send = await screen.findByRole("button", { name: "Send again" });
    closed = true;
    await user.click(send);
    expect(
      await within(await screen.findByRole("region", { name: "Notifications" })).findByText(
        "Lakeside Example Group is closed, so nothing about its people can be changed. Nothing was changed.",
      ),
    ).toBeInTheDocument();
    expect(await screen.findByText("This dealer is closed")).toBeInTheDocument();
    // Not "no longer waiting": the banner is not shown for a Closed dealer at all.
    expect(screen.queryByText(/The dealer was created but the invitation email could not be sent/)).not.toBeInTheDocument();
    expect(screen.queryByText(/no longer waiting/)).not.toBeInTheDocument();
  });

  it("Send_again_while_the_dealers_people_are_being_changed_says_to_try_again", async () => {
    fakeCreate({ inviteSent: false });
    fakeResend(() => problemResponse(503, "service-unavailable", "Another change to the dealer's people is in progress."));
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await user.click(await screen.findByRole("button", { name: "Send again" }));
    expect(await screen.findByText("The dealer's people are being changed right now. Try again in a moment.")).toBeInTheDocument();
    expect(screen.queryByText("Another change to the dealer's people is in progress.")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Send again" })).toBeInTheDocument();
  });

  it("Send_again_reads_the_dealers_people_again", async () => {
    fakeCreate({ inviteSent: false });
    fakeResend(() => new HttpResponse(null, { status: 204 }));
    await openForm();
    let peopleReads = 0;
    server.use(
      http.get("/ops/tenants/:tenantId/people", () => {
        peopleReads += 1;
        return undefined;
      }),
    );
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await screen.findByRole("region", { name: "People and access" });
    await waitFor(() => {
      expect(peopleReads).toBe(1);
    });
    await user.click(await screen.findByRole("button", { name: "Send again" }));
    expect(await within(await screen.findByRole("region", { name: "Notifications" })).findByText("Invitation sent.")).toBeInTheDocument();
    await waitFor(() => {
      expect(peopleReads).toBe(2);
    });
  });

  it("Double_submit_sends_one_request", async () => {
    const bodies = fakeCreate({ hold: true });
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);

    await user.dblClick(createButton());
    expect(createButton()).toHaveAttribute("aria-disabled", "true");
    // Enter in a field while saving does not send it again either.
    await user.type(adminName(), "{Enter}");
    await user.click(createButton());
    bodies.release();

    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(createdId));
    });
    expect(bodies).toHaveLength(1);
  });

  it("two quick Enter presses send one request", async () => {
    const bodies = fakeCreate({ hold: true });
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);
    // Both presses land before the busy state can render.
    await user.type(adminEmail(), "{Enter}{Enter}");
    bodies.release();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(createdId));
    });
    expect(bodies).toHaveLength(1);
  });

  it("the busy button does not submit at all while saving", async () => {
    // The ref guard would stop a second save only after the form's checks ran; the busy button stops the attempt itself, so an
    // emptied field shows no error.
    const bodies = fakeCreate({ hold: true });
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await waitFor(() => {
      expect(createButton()).toHaveAttribute("aria-disabled", "true");
    });
    await user.clear(groupName());
    await user.click(createButton());
    expect(screen.queryByText("Enter the dealer group name.")).not.toBeInTheDocument();
    bodies.release();
    await waitFor(() => {
      expect(bodies).toHaveLength(1);
    });
  });

  it("Back to the dealer list is inert while saving, and says why", async () => {
    const create = fakeCreate({ hold: true });
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    const back = await screen.findByRole("link", { name: "Back to the dealer list" });
    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Back to the dealer list" })).toHaveAttribute("aria-disabled", "true");
    });
    expect(screen.getByRole("link", { name: "Back to the dealer list" })).toHaveAccessibleDescription(
      "Saving. Stay on this page until it finishes.",
    );
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(screen.getByRole("link", { name: "Back to the dealer list" }));
    expect(app.location()).toBe(paths.newDealer);
    expect(back).toBeDefined();
    create.release();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(createdId));
    });
  });

  it("leaving during a save: success is a toast and does not pull the person back", async () => {
    const create = fakeCreate({ hold: true });
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    create.release();

    const toasts = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(await toasts.findByText("The dealer “Lakeside Example Group” was created.")).toBeInTheDocument();
    expect(app.location()).toBe(paths.dealers);
    expect(app.locations).not.toContain(paths.dealer(createdId));
  });

  it("leaving during a save: a failed invitation is a warning that names the dealer group for engineering", async () => {
    const create = fakeCreate({ hold: true, inviteSent: false });
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    create.release();

    const toasts = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(
      await toasts.findByText(
        "The dealer “Lakeside Example Group” was created, but the invitation email could not be sent. " +
          "Ask engineering to send it again.",
      ),
    ).toBeInTheDocument();
  });

  it("leaving during a save: an unconfirmed failure is a toast telling the person to check the list", async () => {
    const create = fakeCreate({ hold: true, respond: () => HttpResponse.error() });
    const app = await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    await user.click(within(screen.getByRole("navigation", { name: "Main menu" })).getByRole("link", { name: "Dealers" }));
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    create.release();

    const toasts = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(
      await toasts.findByText(
        "We could not confirm whether the dealer “Lakeside Example Group” was created. " +
          "Check the dealer list before you create it again.",
      ),
    ).toBeInTheDocument();
    expect(app.location()).toBe(paths.dealers);
  });

  it("a new attempt clears an old banner, even one that fails the form's own checks", async () => {
    fakeCreate({ respond: () => problemResponse(400, "validation-failed", "The request is not valid.", { detail: "Unknown plan." }) });
    await openForm();
    const user = userEvent.setup();
    await fill(user);
    await user.click(createButton());
    expect(await screen.findByRole("alert")).toHaveTextContent("The dealer was not created.");

    await user.clear(groupName());
    await user.click(createButton());
    expect(await screen.findByText("Enter the dealer group name.")).toBeInTheDocument();
    expect(screen.queryByText("The dealer was not created.")).not.toBeInTheDocument();
  });

  it("Required_fields_are_marked_and_validated_before_sending", async () => {
    const bodies = fakeCreate();
    // A browser zone outside the list: no default, so the time zone must be chosen.
    await openForm({ browserTimeZone: "Europe/Paris" });
    const user = userEvent.setup();

    for (const control of [groupName(), storeName(), dealerCode(), timeZone(), plan(), adminName(), adminEmail()]) {
      expect(control).toHaveAccessibleName(expect.stringContaining("(required)") as string);
      expect(control).toHaveAttribute("aria-required", "true");
    }
    expect(timeZone()).toHaveValue("");
    // No default, so the help does not talk about one.
    expect(timeZone()).toHaveAccessibleDescription("The dealer's local time. It is used for things like when messages may be sent.");
    // The dealer code's rule is told as help.
    expect(dealerCode()).toHaveAccessibleDescription(expect.stringContaining("Up to 40 characters") as string);

    await user.click(createButton());
    expect(await screen.findByText("Enter the dealer group name.")).toBeInTheDocument();
    expect(screen.getByText("Enter the first store's name.")).toBeInTheDocument();
    expect(screen.getByText("Enter the dealer code.")).toBeInTheDocument();
    expect(screen.getByText("Choose a time zone.")).toBeInTheDocument();
    expect(screen.getByText("Choose a plan.")).toBeInTheDocument();
    expect(screen.getByText("Enter the administrator's name.")).toBeInTheDocument();
    expect(screen.getByText("Enter the administrator's email address.")).toBeInTheDocument();
    await waitFor(() => {
      expect(groupName()).toHaveFocus();
    });
    expect(groupName()).toHaveAttribute("aria-invalid", "true");
    expect(await axe(document.body)).toHaveNoViolations();

    // Only spaces count as empty; the limits are the server's (after trimming); an address needs an "@" and nothing more.
    await user.type(groupName(), "   ");
    await user.type(storeName(), "S".repeat(101));
    await user.type(dealerCode(), "D".repeat(41));
    await user.type(adminEmail(), "robin.admin");
    await user.click(createButton());
    expect(await screen.findByText("The first store's name can be up to 100 characters.")).toBeInTheDocument();
    expect(screen.getByText("Enter the dealer group name.")).toBeInTheDocument();
    expect(screen.getByText("The dealer code can be up to 40 characters.")).toBeInTheDocument();
    expect(screen.getByText("Enter an email address with an @, like name@example.com.")).toBeInTheDocument();

    // Fields in error are checked again as they change.
    await user.type(adminEmail(), "@example");
    await waitFor(() => {
      expect(screen.queryByText("Enter an email address with an @, like name@example.com.")).not.toBeInTheDocument();
    });
    expect(bodies).toHaveLength(0);
  });
});
