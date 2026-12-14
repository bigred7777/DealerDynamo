import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { useNavigate } from "react-router";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { fakeAccountServer } from "../../test/fakeAccount";
import { anyDealerOnboarding } from "../../test/fixtures/onboarding";
import {
  fakeDealer,
  fakeServerNow,
  fakeTenantId,
  opsPerson,
  opsResetRetryAfterSeconds,
  tenantDetail,
  type OpsPersonFixture,
  type TenantDetail,
} from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { DealerLayout } from "./DealerLayout";

const lakesideId = fakeTenantId(7);
const dealerName = "Lakeside Fictional Motors";
const avaId = "00000000-0000-4000-8000-0000000000a1";
const benId = "00000000-0000-4000-8000-0000000000b2";
const caraId = "00000000-0000-4000-8000-0000000000c3";
const danId = "00000000-0000-4000-8000-0000000000d4";
const eveId = "00000000-0000-4000-8000-0000000000e5";
const finId = "00000000-0000-4000-8000-0000000000f6";

/** Ava and Ben invited as administrators; Cara an Active administrator; Dan Active; Eve deactivated after joining; Fin withdrawn. */
const everyone: OpsPersonFixture[] = [
  opsPerson({ userId: avaId, displayName: "Ava Example", state: "Invited", isAdministrator: true, joined: false }),
  opsPerson({ userId: benId, displayName: "Ben Example", state: "Invited", isAdministrator: true, joined: false }),
  opsPerson({ userId: caraId, displayName: "Cara Example", isAdministrator: true }),
  opsPerson({ userId: danId, displayName: "Dan Example" }),
  opsPerson({ userId: eveId, displayName: "Eve Example", state: "Deactivated" }),
  opsPerson({ userId: finId, displayName: "Fin Example", state: "Deactivated", joined: false }),
];

function lakeside(overrides: Partial<TenantDetail> = {}): TenantDetail {
  return tenantDetail({ id: lakesideId, name: dealerName, ...overrides });
}

function Leave() {
  const navigate = useNavigate();
  return (
    <button type="button" onClick={() => void navigate(paths.dealers)}>
      Test leave
    </button>
  );
}

async function openDealer(tenant: TenantDetail = lakeside(), people: OpsPersonFixture[] = everyone) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...anyDealerOnboarding());
  const fake = fakeDealer(tenant, { people });
  server.use(...fake.handlers);
  const app = renderApp(paths.dealerTexting(tenant.id), <Leave />, {
    routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
  });
  await screen.findByRole("heading", { level: 1, name: tenant.name });
  return { app, fake, user: userEvent.setup() };
}

const section = () => screen.getByRole("region", { name: "People and access" });
const table = async () => within(section()).findByRole("table", { name: `People at ${dealerName}` });
const sendFor = (name: string) => within(section()).getByRole("button", { name: `Send invitation again, ${name}` });
const toasts = async () => within(await screen.findByRole("region", { name: "Notifications" }));
const dialog = async () => within(await screen.findByRole("dialog"));
/** The section's notice: the focusable wrapper of the Banner saying what the last write did. */
const notice = () => screen.getByTestId("people-notice");

/** The table row of `name`. */
async function rowOf(name: string) {
  const header = await within(await table()).findByRole("rowheader", { name });
  return within(header.closest("tr") as HTMLElement);
}

/** The pending administrator's list item. */
function pendingOf(name: string) {
  return within(section()).getByText(`${name} has not accepted the invitation yet.`).closest("li") as HTMLElement;
}

async function openAction(user: ReturnType<typeof userEvent.setup>, action: "Make administrator" | "Reset two-factor", name: string) {
  await user.click((await rowOf(name)).getByRole("button", { name: `${action}, ${name}` }));
  return dialog();
}

/** A gate: the answer waits until `release()`. */
function gate() {
  let release: () => void = () => undefined;
  const opened = new Promise<void>((resolve) => {
    release = resolve;
  });
  return { opened, release };
}

describe("People and access", () => {
  it("replaces Administrator invitations, lists everyone by name with their status and passes axe", async () => {
    await openDealer();
    expect(screen.queryByRole("region", { name: "Administrator invitations" })).not.toBeInTheDocument();
    expect(within(section()).getByRole("heading", { level: 2, name: "People and access" })).toBeInTheDocument();
    expect(within(section()).getByText(/Use these tools when the dealer cannot help themselves/)).toBeInTheDocument();
    const rows = within(await table()).getAllByRole("row").slice(1);
    expect(rows.map((row) => Array.from(row.querySelectorAll("th, td")).slice(0, 3).map((cell) => cell.textContent))).toEqual([
      ["Ava Example", "Invited, not joined yet", "Yes"],
      ["Ben Example", "Invited, not joined yet", "Yes"],
      ["Cara Example", "Active", "Yes"],
      ["Dan Example", "Active", "No"],
      ["Eve Example", "Deactivated", "No"],
      ["Fin Example", "Invitation withdrawn", "No"],
    ]);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("offers Make administrator for Active non-administrators and Reset two-factor for anyone who joined", async () => {
    await openDealer();
    const buttons = async (name: string) =>
      (await rowOf(name)).queryAllByRole("button").map((button) => button.getAttribute("aria-label"));
    expect(await buttons("Ava Example")).toEqual([]);
    expect(await buttons("Cara Example")).toEqual(["Reset two-factor, Cara Example"]);
    expect(await buttons("Dan Example")).toEqual(["Make administrator, Dan Example", "Reset two-factor, Dan Example"]);
    expect(await buttons("Eve Example")).toEqual(["Reset two-factor, Eve Example"]);
    expect(await buttons("Fin Example")).toEqual([]);
    // The visible words lead the accessible name (WCAG 2.5.3).
    expect((await rowOf("Dan Example")).getByRole("button", { name: "Make administrator, Dan Example" })).toHaveTextContent(/^Make administrator$/);
  });

  it("never shows an address, even one the list were to carry", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...anyDealerOnboarding());
    const fake = fakeDealer(lakeside(), { people: everyone });
    server.use(...fake.handlers);
    // A list that carries each person's address (the server never sends one): the section still shows names only.
    server.use(
      http.get("/ops/tenants/:tenantId/people", () =>
        HttpResponse.json(
          fake.people().map(({ userId, displayName, state, isAdministrator, joined, email }) => ({
            userId,
            displayName,
            state,
            isAdministrator,
            joined,
            email,
          })),
        ),
      ),
    );
    renderApp(paths.dealerTexting(lakesideId), undefined, {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    });
    await screen.findByRole("heading", { level: 1, name: dealerName });
    await (await rowOf("Dan Example")).findByText("Active");
    expect(section().textContent).not.toContain("@");
    expect(section().textContent).not.toContain("example.com");
  });

  it("is not shown for a Closed dealer, and does not read its people", async () => {
    const { fake } = await openDealer(lakeside({ status: "Closed" }));
    expect(screen.getByText("This dealer is closed")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "People and access" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Invite an administrator|Make administrator|Reset two-factor|Send invitation again/ })).not.toBeInTheDocument();
    expect(fake.peopleRequests()).toBe(0);
  });

  it("says when no one is listed and when nobody is waiting to join", async () => {
    await openDealer(lakeside(), []);
    expect(await within(section()).findByText("No one is listed at this dealer yet.")).toBeInTheDocument();
    expect(within(section()).queryByRole("heading", { name: "Administrators waiting to join" })).not.toBeInTheDocument();
    expect(within(section()).getByRole("button", { name: "Invite an administrator" })).toBeInTheDocument();
  });

  it("says the people could not be loaded, offers Try again, and still offers an invitation", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...anyDealerOnboarding());
    const fake = fakeDealer(lakeside(), { people: everyone });
    let fail = true;
    server.use(...fake.handlers);
    server.use(
      http.get("/ops/tenants/:tenantId/people", () => (fail ? problemResponse(500, "server-error", "Something failed.") : undefined)),
    );
    renderApp(paths.dealerTexting(lakesideId), undefined, {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    });
    await screen.findByRole("heading", { level: 1, name: dealerName });
    const failed = await within(section()).findByRole("alert");
    expect(failed).toHaveTextContent("The dealer's people could not be loaded.");
    expect(within(section()).queryByRole("table")).not.toBeInTheDocument();
    expect(within(section()).getByRole("button", { name: "Invite an administrator" })).toBeInTheDocument();
    fail = false;
    await userEvent.setup().click(within(failed).getByRole("button", { name: "Try again" }));
    expect(await table()).toBeInTheDocument();
  });

  it("a list refused (4xx) says so without Try again, which could not help", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...anyDealerOnboarding());
    server.use(...fakeDealer(lakeside(), { people: everyone }).handlers);
    server.use(http.get("/ops/tenants/:tenantId/people", () => problemResponse(403, "forbidden", "You do not have access to this.")));
    renderApp(paths.dealerTexting(lakesideId), undefined, {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    });
    await screen.findByRole("heading", { level: 1, name: dealerName });
    const failed = await within(section()).findByRole("alert");
    expect(failed).toHaveTextContent("The dealer's people could not be loaded.");
    expect(within(failed).queryByRole("button", { name: "Try again" })).not.toBeInTheDocument();
  });

  it("shows a spinner while the people load", async () => {
    server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
    server.use(...anyDealerOnboarding());
    const fake = fakeDealer(lakeside(), { people: everyone });
    const wait = gate();
    server.use(...fake.handlers);
    server.use(
      http.get("/ops/tenants/:tenantId/people", async () => {
        await wait.opened;
        return undefined;
      }),
    );
    renderApp(paths.dealerTexting(lakesideId), undefined, {
      routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
    });
    await screen.findByRole("heading", { level: 1, name: dealerName });
    expect(await within(section()).findByText("Loading the dealer's people")).toBeInTheDocument();
    wait.release();
    expect(await table()).toBeInTheDocument();
  });

  describe("Administrators waiting to join", () => {
    it("lists each administrator who has not accepted, from the people list, with a send button each", async () => {
      await openDealer();
      await table();
      const pending = within(section()).getByRole("heading", { level: 3, name: "Administrators waiting to join" });
      expect(pending).toBeInTheDocument();
      const list = within(section()).getAllByRole("list")[0] as HTMLElement;
      expect(within(list).getAllByRole("listitem").map((item) => item.querySelector("p")?.textContent)).toEqual([
        "Ava Example has not accepted the invitation yet.",
        "Ben Example has not accepted the invitation yet.",
      ]);
      expect(sendFor("Ava Example")).toHaveTextContent(/^Send invitation again/);
    });

    it("sends for that person once, says so in place and moves focus to the words", async () => {
      const { fake, user } = await openDealer();
      await table();
      const wait = gate();
      fake.answerPeopleWith(async (operation) => {
        if (operation === "resend") await wait.opened;
        return undefined;
      });
      await user.click(sendFor("Ben Example"));
      await user.click(sendFor("Ben Example"));
      wait.release();
      const words = await within(pendingOf("Ben Example")).findByText(
        "The invitation was sent to Ben Example again. The earlier link no longer works.",
      );
      await waitFor(() => {
        expect(words.parentElement).toHaveFocus();
      });
      expect(fake.peopleCalls.map((call) => [call.operation, call.userId])).toEqual([["resend", benId]]);
      expect(sendFor("Ben Example")).toBeInTheDocument();
      expect(within(pendingOf("Ava Example")).queryByText(/The invitation was sent/)).not.toBeInTheDocument();
    });

    it("says the email could not be sent (502 invite-email-failed)", async () => {
      const { fake, user } = await openDealer();
      await table();
      fake.failNextInvitation();
      await user.click(sendFor("Ava Example"));
      const words = await within(pendingOf("Ava Example")).findByText(
        "A new invitation was made, but the email could not be sent. Try again later.",
      );
      await waitFor(() => {
        expect(words.parentElement).toHaveFocus();
      });
      expect(sendFor("Ava Example")).toBeInTheDocument();
    });

    it("no longer waiting (409): reads the list again, which takes the row away, and the section says so", async () => {
      const { fake, user } = await openDealer();
      await table();
      // Ava accepted meanwhile: the server refuses the send, and the list read again shows her Active.
      fake.setPeople(fake.people().map((p) => (p.userId === avaId ? { ...p, state: "Active" as const, joined: true } : p)));
      await user.click(sendFor("Ava Example"));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Ava Example is no longer waiting for an invitation.");
      expect(notice()).toHaveTextContent("The list has been read again.");
      expect(notice()).toHaveAttribute("data-tone", "warn");
      await waitFor(() => {
        expect(within(section()).queryByText("Ava Example has not accepted the invitation yet.")).not.toBeInTheDocument();
      });
      expect(sendFor("Ben Example")).toBeInTheDocument();
      expect(notice()).toHaveFocus();
    });

    it("no longer listed (404): reads the list again and the section says so", async () => {
      const { fake, user } = await openDealer();
      await table();
      const reads = fake.peopleRequests();
      fake.answerPeopleWith((operation) => (operation === "resend" ? problemResponse(404, "not-found", "The person was not found.") : undefined));
      await user.click(sendFor("Ava Example"));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Ava Example is no longer listed at this dealer. Nothing was changed.");
      expect(notice()).toHaveTextContent("The list has been read again.");
      await waitFor(() => {
        expect(fake.peopleRequests()).toBeGreaterThan(reads);
      });
    });

    it("says the dealer's people are being changed (503)", async () => {
      const { fake, user } = await openDealer();
      await table();
      fake.answerPeopleWith(() => problemResponse(503, "service-unavailable", "The dealer's people are being changed right now."));
      await user.click(sendFor("Ava Example"));
      expect(
        await within(pendingOf("Ava Example")).findByText("The dealer's people are being changed right now. Try again in a moment."),
      ).toBeInTheDocument();
    });

    it("uses the console's usual failure wording for anything else, and the same words twice still take focus", async () => {
      const { fake, user } = await openDealer();
      await table();
      fake.answerPeopleWith(() => problemResponse(422, "something-else", "Something else was refused."));
      await user.click(sendFor("Ava Example"));
      const row = pendingOf("Ava Example");
      expect(await within(row).findByText("The invitation was not sent again.")).toBeInTheDocument();
      expect(within(row).getByText("Something else was refused.")).toBeInTheDocument();
      await waitFor(() => {
        expect(within(row).getByText("The invitation was not sent again.").parentElement).toHaveFocus();
      });
      await user.click(sendFor("Ava Example"));
      await waitFor(() => {
        expect(within(row).getByText("The invitation was not sent again.").parentElement).toHaveFocus();
      });
    });

    it("a dealer closed meanwhile (409 tenant-closed): a toast, and the page becomes read-only", async () => {
      const { fake, user } = await openDealer();
      await table();
      fake.setTenant({ ...fake.current(), status: "Closed" });
      await user.click(sendFor("Ava Example"));
      expect(
        await (await toasts()).findByText(`${dealerName} is closed, so nothing about its people can be changed. Nothing was changed.`),
      ).toBeInTheDocument();
      expect(await screen.findByText("This dealer is closed")).toBeInTheDocument();
      expect(screen.queryByRole("region", { name: "People and access" })).not.toBeInTheDocument();
    });
  });

  describe("Make administrator", () => {
    it("asks for a reason in a dialog that says what happens, passes axe, and Cancel sends nothing", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      expect(screen.getByRole("dialog", { name: "Make Dan Example an administrator?" })).toHaveAccessibleDescription(
        `They get the Administrator role at every store of ${dealerName}, so they can do everything there and manage the dealer's people. Their other roles stay. We email them to tell them.`,
      );
      // The count (always shown, and tied to the field as the status dialog's is), then the help.
      expect(box.getByRole("textbox", { name: /Reason/ })).toHaveAccessibleDescription(
        "0 of 500 characters Why you are making this change. It is kept in DealerDynamo's own records with your staff account. The " +
          "dealer's History shows the change as made by “DealerDynamo staff” and never the reason.",
      );
      expect(await axe(document.body)).toHaveNoViolations();
      await user.click(box.getByRole("button", { name: "Cancel" }));
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect((await rowOf("Dan Example")).getByRole("button", { name: "Make administrator, Dan Example" })).toHaveFocus();
      expect(fake.peopleCalls).toEqual([]);
    });

    it("Cancel after an earlier notice returns focus to the button that opened the dialog, not the notice", async () => {
      const { user } = await openDealer();
      let box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      box = await openAction(user, "Reset two-factor", "Cara Example");
      await user.click(box.getByRole("button", { name: "Cancel" }));
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect((await rowOf("Cara Example")).getByRole("button", { name: "Reset two-factor, Cara Example" })).toHaveFocus();
    });

    it("Cancel after a write that went through unconfirmed, whose button has gone, moves focus to the section heading", async () => {
      const { fake, user } = await openDealer();
      // The change is made, but the answer is a server error: the dialog says it could not be confirmed, and the list read again
      // shows Dan as an administrator, so the button that opened the dialog is gone.
      fake.answerPeopleWith((operation) => {
        if (operation !== "make") return undefined;
        fake.setPeople(fake.people().map((p) => (p.userId === danId ? { ...p, isAdministrator: true } : p)));
        return problemResponse(500, "server-error", "Something failed.");
      });
      const box = await openAction(user, "Make administrator", "Dan Example");
      // Behind the modal dialog, which hides the page from the accessibility tree while it is open: found by its label.
      const makeDan = () => document.querySelector('button[aria-label="Make administrator, Dan Example"]');
      expect(makeDan()).not.toBeNull();
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      expect(await box.findByRole("alert")).toHaveTextContent("We could not confirm whether Dan Example was made an administrator.");
      await waitFor(() => {
        expect(makeDan()).toBeNull();
      });
      await user.click(box.getByRole("button", { name: "Cancel" }));
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(within(section()).getByRole("heading", { level: 2, name: "People and access" })).toHaveFocus();
    });

    it("Cancel after a click that did not focus the button (the page had focus) moves focus to the section heading", async () => {
      const { user } = await openDealer();
      const makeDan = (await rowOf("Dan Example")).getByRole("button", { name: "Make administrator, Dan Example" });
      // Some browsers (Safari) do not focus a button on click: the page itself, document.body, is what had focus.
      if (document.activeElement instanceof HTMLElement) document.activeElement.blur();
      expect(document.activeElement).toBe(document.body);
      fireEvent.click(makeDan);
      const box = await dialog();
      await user.click(box.getByRole("button", { name: "Cancel" }));
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(within(section()).getByRole("heading", { level: 2, name: "People and access" })).toHaveFocus();
    });

    it("a malformed request (400 validation-failed without errors): the general words in the dialog, the reason kept", async () => {
      const { fake, user } = await openDealer();
      fake.answerPeopleWith(() => problemResponse(400, "validation-failed", "The request is not valid."));
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      const alert = await box.findByRole("alert");
      expect(alert).toHaveTextContent("Nothing was changed.");
      expect(alert).toHaveTextContent("The request is not valid.");
      expect(alert).not.toHaveTextContent("Correct the fields");
      await waitFor(() => {
        expect(alert.parentElement).toHaveFocus();
      });
      expect(box.getByRole("textbox", { name: /Reason/ })).toHaveValue("Asked by the owner");
      expect(box.getByRole("textbox", { name: /Reason/ })).not.toHaveAttribute("aria-invalid");
    });

    it("keeps nothing of the reason in the mutation cache once the write is done", async () => {
      const { app, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Ticket 4521: the only administrator left");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      await waitFor(() => {
        expect(app.queryClient.getMutationCache().getAll()).toEqual([]);
      });
    });

    it("needs a reason of 1 to 500 characters before anything is sent", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "   ");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      expect(await box.findByText("Enter a reason.")).toBeInTheDocument();
      expect(box.getByRole("textbox", { name: /Reason/ })).toHaveFocus();
      fireEvent.change(box.getByRole("textbox", { name: /Reason/ }), { target: { value: "x".repeat(501) } });
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      expect(await box.findByText("Use 500 characters or fewer.")).toBeInTheDocument();
      expect(fake.peopleCalls).toEqual([]);
    });

    it("makes them an administrator once, says so in the section, focuses it and reads the list again", async () => {
      const { fake, user } = await openDealer();
      const wait = gate();
      fake.answerPeopleWith(async () => {
        await wait.opened;
        return undefined;
      });
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "  Ticket 4521: the only administrator left  ");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await user.keyboard("{Enter}");
      wait.release();
      await waitFor(() => {
        expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      });
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent(
        "Dan Example is now an administrator at every store. We emailed them to say so. Changes to what they can do apply within a minute.",
      );
      expect(notice()).toHaveAttribute("data-tone", "good");
      expect(fake.peopleCalls).toEqual([{ operation: "make", userId: danId, body: { reason: "Ticket 4521: the only administrator left" } }]);
      // Read again: Dan is an administrator now, and no longer offered the action.
      await waitFor(async () => {
        expect((await rowOf("Dan Example")).queryByRole("button", { name: "Make administrator, Dan Example" })).not.toBeInTheDocument();
      });
      // The reason is not shown anywhere on the page once sent.
      expect(document.body.textContent).not.toContain("Ticket 4521");
    });

    it("says, in a warning, when the email to tell them could not be sent", async () => {
      const { fake, user } = await openDealer();
      fake.failNextNotice();
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent(
        "Dan Example is now an administrator at every store, but the email to tell them could not be sent.",
      );
      expect(notice()).toHaveTextContent("Let them know another way, for example through whoever asked for this.");
      expect(notice()).toHaveAttribute("data-tone", "warn");
    });

    it("says nothing was changed when they already were an administrator", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      // Someone made Dan an administrator after the list was read.
      fake.answerPeopleWith(() => HttpResponse.json({ noticeSent: false, alreadyAdministrator: true }));
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Dan Example is already an administrator. Nothing was changed.");
      expect(notice()).toHaveAttribute("data-tone", "neutral");
    });

    it("a person no longer active (409 person-not-active): the dialog closes, the list is read again and the section says why", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      const reads = fake.peopleRequests();
      fake.answerPeopleWith(() =>
        problemResponse(409, "person-not-active", "This person is not active.", {
          detail: "Only an Active person can be made an administrator. Invite a new administrator instead.",
        }),
      );
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(notice()).toHaveTextContent("Dan Example is not active, so they cannot be made an administrator. Nothing was changed.");
      expect(notice()).toHaveTextContent("The list has been read again. To add an administrator, use Invite an administrator.");
      expect(notice()).toHaveAttribute("data-tone", "warn");
      await waitFor(() => {
        expect(fake.peopleRequests()).toBeGreaterThan(reads);
      });
    });

    it("a person no longer listed (404): the dialog closes and the section says so", async () => {
      const { fake, user } = await openDealer();
      fake.answerPeopleWith(() => problemResponse(404, "not-found", "The person was not found."));
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Dan Example is no longer listed at this dealer. Nothing was changed.");
    });

    it("explains refusals inside the dialog, keeping what was typed", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      const cases: [() => Response, string][] = [
        [() => problemResponse(409, "conflict", "This dealership has no administrator role."), "This dealer has no administrator role, so no one can be made an administrator. Tell engineering."],
        [() => problemResponse(503, "service-unavailable", "The dealer's people are being changed right now."), "The dealer's people are being changed right now. Nothing was changed. Try again in a moment."],
        [() => problemResponse(403, "forbidden", "Forbidden."), "You do not have access to change this dealer's people. If you think you should, ask whoever manages staff accounts."],
        [() => problemResponse(422, "something-else", "Something else was refused."), "Something else was refused."],
      ];
      for (const [answer, words] of cases) {
        fake.answerPeopleWith(answer);
        await user.click(box.getByRole("button", { name: "Make administrator" }));
        const alert = await box.findByRole("alert");
        await waitFor(() => {
          expect(alert).toHaveTextContent(words);
        });
        expect(alert).toHaveTextContent("Nothing was changed.");
        await waitFor(() => {
          expect(alert.parentElement).toHaveFocus();
        });
        expect(box.getByRole("textbox", { name: /Reason/ })).toHaveValue("Asked by the owner");
      }
    });

    it("a server refusal of the reason goes on the field", async () => {
      const { fake, user } = await openDealer();
      fake.answerPeopleWith(() =>
        problemResponse(400, "validation-failed", "The request is not valid.", { errors: { reason: "Required, 1 to 500 characters." } }),
      );
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      expect(await box.findByText("Enter a reason of 1 to 500 characters.")).toBeInTheDocument();
      expect(box.getByRole("alert")).toHaveTextContent("Correct the fields marked with a problem, then try again.");
      // The field takes focus, not the banner (whose alert is still announced).
      await waitFor(() => {
        expect(box.getByRole("textbox", { name: /Reason/ })).toHaveFocus();
      });
      expect(box.getByRole("alert").parentElement).not.toHaveFocus();
    });

    it("no answer: says it could not be confirmed, keeps the dialog and reads the list again", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      const reads = fake.peopleRequests();
      fake.answerPeopleWith(() => HttpResponse.error());
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      const alert = await box.findByRole("alert");
      expect(alert).toHaveTextContent("We could not confirm whether Dan Example was made an administrator.");
      expect(alert).toHaveTextContent("What you typed is still here. Check the list before you try again.");
      await waitFor(() => {
        expect(fake.peopleRequests()).toBeGreaterThan(reads);
      });
    });

    it("a dealer closed meanwhile (409 tenant-closed): the dialog closes, a toast says so and the page becomes read-only", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Make administrator", "Dan Example");
      fake.setTenant({ ...fake.current(), status: "Closed" });
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      expect(
        await (await toasts()).findByText(`${dealerName} is closed, so nothing about its people can be changed. Nothing was changed.`),
      ).toBeInTheDocument();
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(await screen.findByText("This dealer is closed")).toBeInTheDocument();
      expect(screen.queryByRole("region", { name: "People and access" })).not.toBeInTheDocument();
      await waitFor(() => {
        expect(screen.getByRole("heading", { level: 1, name: dealerName })).toHaveFocus();
      });
    });

    it("an answer after the page was left comes as a toast", async () => {
      const { fake, user } = await openDealer();
      const wait = gate();
      fake.answerPeopleWith(async () => {
        await wait.opened;
        return undefined;
      });
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      // The dialog is modal, so this stands in for the browser's Back button.
      fireEvent.click(screen.getByText("Test leave"));
      await screen.findByRole("heading", { level: 1, name: "Dealers" });
      wait.release();
      expect(
        await (await toasts()).findByText(
          "Dan Example is now an administrator at every store. We emailed them to say so. Changes to what they can do apply within a minute.",
        ),
      ).toBeInTheDocument();
    });
  });

  describe("an answer after the page was left", () => {
    /** Sends Make administrator for Dan with `answer` held until the page is left, then lets it go (`before` sets the fake up). */
    async function sendThenLeave(answer: () => Response | undefined, before: (fake: Awaited<ReturnType<typeof openDealer>>["fake"]) => void = () => undefined) {
      const { fake, user } = await openDealer();
      before(fake);
      const wait = gate();
      fake.answerPeopleWith(async () => {
        await wait.opened;
        return answer();
      });
      const box = await openAction(user, "Make administrator", "Dan Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Asked by the owner");
      await user.click(box.getByRole("button", { name: "Make administrator" }));
      // The dialog is modal, so this stands in for the browser's Back button.
      fireEvent.click(screen.getByText("Test leave"));
      await screen.findByRole("heading", { level: 1, name: "Dealers" });
      wait.release();
    }

    it("a refusal: a toast says it was not made", async () => {
      await sendThenLeave(() => problemResponse(403, "forbidden", "Forbidden."));
      expect(await (await toasts()).findByText("Dan Example was not made an administrator.")).toBeInTheDocument();
    });

    it("no answer: a toast says it could not be confirmed", async () => {
      await sendThenLeave(() => HttpResponse.error());
      expect(
        await (await toasts()).findByText(
          "We could not confirm whether Dan Example was made an administrator. Check the dealer's People and access before you try again.",
        ),
      ).toBeInTheDocument();
    });

    it("made, but the email was not sent: the toast keeps what to do about it", async () => {
      await sendThenLeave(
        () => undefined,
        (fake) => {
          fake.failNextNotice();
        },
      );
      expect(
        await (await toasts()).findByText(
          "Dan Example is now an administrator at every store, but the email to tell them could not be sent. Let them know another " +
            "way, for example through whoever asked for this.",
        ),
      ).toBeInTheDocument();
    });
  });

  describe("Reset two-factor", () => {
    it("asks for a reason in a dialog that says what happens, and passes axe", async () => {
      const { user } = await openDealer();
      const box = await openAction(user, "Reset two-factor", "Cara Example");
      expect(screen.getByRole("dialog", { name: "Reset Cara Example's two-factor?" })).toHaveAccessibleDescription(
        /Their authenticator app and recovery codes stop working.*Their password does not change.*really comes from them or their dealer\./,
      );
      expect(box.getByRole("button", { name: "Reset two-factor" })).toBeInTheDocument();
      expect(box.getByRole("button", { name: "Cancel" })).toBeInTheDocument();
      expect(await axe(document.body)).toHaveNoViolations();
    });

    it("resets once, says so in the section and focuses it", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Reset two-factor", "Eve Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Lost phone, checked by call back");
      await user.click(box.getByRole("button", { name: "Reset two-factor" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      // Eve is Deactivated: she cannot be signed in, so nothing is said about signing out.
      expect(within(notice()).getByText("Eve Example's two-factor is reset.")).toBeInTheDocument();
      expect(notice()).not.toHaveTextContent("signed out");
      expect(notice()).toHaveTextContent(
        "We emailed them to say so. The next time they sign in, they enter their password and set up their authenticator app again.",
      );
      expect(notice()).toHaveAttribute("data-tone", "good");
      expect(fake.peopleCalls).toEqual([{ operation: "reset", userId: eveId, body: { reason: "Lost phone, checked by call back" } }]);
    });

    it("says, in a warning, when the email to tell them could not be sent", async () => {
      const { fake, user } = await openDealer();
      fake.failNextNotice();
      const box = await openAction(user, "Reset two-factor", "Cara Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Lost phone");
      await user.click(box.getByRole("button", { name: "Reset two-factor" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Cara Example's two-factor is reset, but the email to tell them could not be sent.");
      expect(notice()).toHaveTextContent("Let them know another way, for example through whoever asked for this.");
      expect(notice()).toHaveAttribute("data-tone", "warn");
    });

    it("over the hourly limit (429): says when to try again, from Retry-After", async () => {
      const { fake, user } = await openDealer();
      fake.spendResets(10);
      const box = await openAction(user, "Reset two-factor", "Cara Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Lost phone");
      await user.click(box.getByRole("button", { name: "Reset two-factor" }));
      const alert = await box.findByRole("alert");
      const minutes = Math.ceil(opsResetRetryAfterSeconds / 60);
      expect(alert).toHaveTextContent(
        `Two-factor can be reset up to 10 times an hour for each dealer, counting resets by the dealer's own administrators. Try again in about ${String(minutes)} minutes.`,
      );
      expect(alert).toHaveTextContent("Nothing was changed.");
    });

    it("an account the server refuses (409 person-not-joined for someone who joined): the section says it needs an engineer", async () => {
      const { fake, user } = await openDealer();
      const box = await openAction(user, "Reset two-factor", "Dan Example");
      fake.answerPeopleWith(() => problemResponse(409, "person-not-joined", "This person has not joined yet."));
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Lost phone");
      await user.click(box.getByRole("button", { name: "Reset two-factor" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Dan Example's two-factor could not be reset. Their account needs an engineer to look at it.");
      expect(notice()).toHaveTextContent("Nothing was changed.");
      expect(notice()).not.toHaveTextContent("not joined");
      expect(notice()).toHaveAttribute("data-tone", "warn");
    });

    it("no answer from the server (500): says it could not be confirmed", async () => {
      const { fake, user } = await openDealer();
      fake.answerPeopleWith(() => problemResponse(500, "server-error", "Something failed."));
      const box = await openAction(user, "Reset two-factor", "Cara Example");
      await user.type(box.getByRole("textbox", { name: /Reason/ }), "Lost phone");
      await user.click(box.getByRole("button", { name: "Reset two-factor" }));
      expect(await box.findByRole("alert")).toHaveTextContent("We could not confirm whether Cara Example's two-factor was reset.");
    });
  });

  describe("Invite an administrator", () => {
    async function openInvite(user: ReturnType<typeof userEvent.setup>) {
      await user.click(within(section()).getByRole("button", { name: "Invite an administrator" }));
      return dialog();
    }

    async function fill(box: Awaited<ReturnType<typeof dialog>>, user: ReturnType<typeof userEvent.setup>, values: { name: string; email: string; reason: string }) {
      if (values.name !== "") await user.type(box.getByRole("textbox", { name: /^Name/ }), values.name);
      if (values.email !== "") await user.type(box.getByRole("textbox", { name: /^Email address/ }), values.email);
      if (values.reason !== "") await user.type(box.getByRole("textbox", { name: /^Reason/ }), values.reason);
    }

    it("asks for a name, an address and a reason, and passes axe", async () => {
      const { user } = await openDealer();
      const box = await openInvite(user);
      expect(screen.getByRole("dialog", { name: "Invite an administrator" })).toHaveAccessibleDescription(
        `We email them a link to join ${dealerName} as an administrator at every store. The link works for 7 days.`,
      );
      expect(box.getByRole("textbox", { name: /^Email address/ })).toHaveAccessibleDescription(/not shown here again/);
      expect(await axe(document.body)).toHaveNoViolations();
    });

    it("checks the fields with the dealer's own rules before sending", async () => {
      const { fake, user } = await openDealer();
      const box = await openInvite(user);
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      expect(await box.findByText("Enter a name.")).toBeInTheDocument();
      expect(box.getByText("Enter an email address.")).toBeInTheDocument();
      expect(box.getByText("Enter a reason.")).toBeInTheDocument();
      expect(box.getByRole("textbox", { name: /^Name/ })).toHaveFocus();
      await fill(box, user, { name: "Gil Example", email: "gil.example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      expect(await box.findByText("Enter a valid email address, like name@example.com.")).toBeInTheDocument();
      expect(fake.peopleCalls).toEqual([]);
    });

    it("invites once, trimmed, says so in the section and lists them as waiting to join", async () => {
      const { fake, user } = await openDealer();
      const box = await openInvite(user);
      await fill(box, user, { name: "  Gil Example ", email: " gil@example.com ", reason: " Only administrator left the dealer " });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      await user.keyboard("{Enter}");
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Gil Example is invited as an administrator. We emailed them a link to join, which works for 7 days.");
      expect(notice()).toHaveAttribute("data-tone", "good");
      expect(fake.peopleCalls).toEqual([
        { operation: "invite", userId: undefined, body: { displayName: "Gil Example", email: "gil@example.com", reason: "Only administrator left the dealer" } },
      ]);
      expect(await within(section()).findByText("Gil Example has not accepted the invitation yet.")).toBeInTheDocument();
      expect(sendFor("Gil Example")).toBeInTheDocument();
      expect(section().textContent).not.toContain("@");
    });

    it("says, in a warning, when the invitation email could not be sent", async () => {
      const { fake, user } = await openDealer();
      fake.failNextInvitation();
      const box = await openInvite(user);
      await fill(box, user, { name: "Gil Example", email: "gil@example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      expect(notice()).toHaveTextContent("Gil Example is invited as an administrator, but the email could not be sent.");
      expect(notice()).toHaveTextContent("They cannot join until they get it. Use Send invitation again under Administrators waiting to join.");
      expect(notice()).toHaveAttribute("data-tone", "warn");
    });

    it("an address in use (409 person-address-in-use): on the field, without naming who has it", async () => {
      const { user } = await openDealer();
      const box = await openInvite(user);
      await fill(box, user, { name: "Gil Example", email: "DAN.EXAMPLE@example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      expect(await box.findByText("Someone at this dealer already has this address.")).toBeInTheDocument();
      const alert = box.getByRole("alert");
      expect(alert).toHaveTextContent("The invitation was not sent.");
      expect(alert).toHaveTextContent(
        "If they are Active in the list, use Make administrator. If they are waiting to join as an administrator, send their invitation " +
          "again. Otherwise staff cannot change them: invite the administrator at another address, or make another Active person an " +
          "administrator, who can then reactivate them or invite them again.",
      );
      expect(screen.getByRole("dialog").textContent).not.toContain("Dan Example");
      expect(box.getByRole("textbox", { name: /^Email address/ })).toHaveFocus();
    });

    it("server field refusals go on their fields, in the dealer's own sentences", async () => {
      const { fake, user } = await openDealer();
      fake.answerPeopleWith(() =>
        problemResponse(400, "validation-failed", "The request is not valid.", {
          errors: { email: "Enter a valid email address, like name@example.com.", displayName: "A name cannot contain hidden or control characters." },
        }),
      );
      const box = await openInvite(user);
      await fill(box, user, { name: "Gil Example", email: "gil@example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      expect(await box.findByText("A name cannot contain hidden or control characters.")).toBeInTheDocument();
      expect(box.getByText("Enter a valid email address, like name@example.com.")).toBeInTheDocument();
      // The first field in error takes focus, not the banner.
      await waitFor(() => {
        expect(box.getByRole("textbox", { name: /^Name/ })).toHaveFocus();
      });
      expect(box.getByRole("alert").parentElement).not.toHaveFocus();
    });

    it("keeps nothing of the address or the reason in the mutation cache once the invitation is sent", async () => {
      const { app, user } = await openDealer();
      const box = await openInvite(user);
      await fill(box, user, { name: "Gil Example", email: "gil@example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      await waitFor(() => {
        expect(notice()).toHaveFocus();
      });
      await waitFor(() => {
        expect(app.queryClient.getMutationCache().getAll()).toEqual([]);
      });
    });

    it("no answer: says it could not be confirmed", async () => {
      const { fake, user } = await openDealer();
      fake.answerPeopleWith(() => HttpResponse.error());
      const box = await openInvite(user);
      await fill(box, user, { name: "Gil Example", email: "gil@example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      expect(await box.findByRole("alert")).toHaveTextContent("We could not confirm whether Gil Example was invited.");
      expect(box.getByRole("textbox", { name: /^Email address/ })).toHaveValue("gil@example.com");
    });

    it("a dealer closed meanwhile (409 tenant-closed): the dialog closes and a toast says so", async () => {
      const { fake, user } = await openDealer();
      const box = await openInvite(user);
      fake.setTenant({ ...fake.current(), status: "Closed" });
      await fill(box, user, { name: "Gil Example", email: "gil@example.com", reason: "Owner asked" });
      await user.click(box.getByRole("button", { name: "Send invitation" }));
      expect(
        await (await toasts()).findByText(`${dealerName} is closed, so nothing about its people can be changed. Nothing was changed.`),
      ).toBeInTheDocument();
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
      expect(await screen.findByText("This dealer is closed")).toBeInTheDocument();
    });
  });

  it("each write is sent once, even when its form is submitted twice before the busy state shows", async () => {
    const { fake, user } = await openDealer();
    const wait = gate();
    fake.answerPeopleWith(async () => {
      await wait.opened;
      return undefined;
    });
    let box = await openAction(user, "Reset two-factor", "Cara Example");
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Lost phone");
    const form = () => screen.getByRole("dialog").querySelector("form") as HTMLFormElement;
    fireEvent.submit(form());
    fireEvent.submit(form());
    await waitFor(() => {
      expect(fake.peopleCalls).toHaveLength(1);
    });
    wait.release();
    await waitFor(() => {
      expect(notice()).toHaveFocus();
    });
    // Cara is Active, so she is signed out (Eve, Deactivated, is not told so: see above).
    expect(within(notice()).getByText("Cara Example's two-factor is reset. They will be signed out within a minute.")).toBeInTheDocument();
    await user.click(within(section()).getByRole("button", { name: "Invite an administrator" }));
    box = await dialog();
    await user.type(box.getByRole("textbox", { name: /^Name/ }), "Gil Example");
    await user.type(box.getByRole("textbox", { name: /^Email address/ }), "gil@example.com");
    await user.type(box.getByRole("textbox", { name: /^Reason/ }), "Owner asked");
    fireEvent.submit(form());
    fireEvent.submit(form());
    await waitFor(() => {
      expect(notice()).toHaveTextContent("Gil Example is invited as an administrator.");
    });
    expect(fake.peopleCalls.map((call) => call.operation)).toEqual(["reset", "invite"]);
  });
});
