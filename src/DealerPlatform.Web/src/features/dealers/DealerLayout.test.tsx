import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import userEvent, { type UserEvent } from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import type { ReactNode } from "react";
import { useNavigate } from "react-router";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { describeReason } from "../../api/reasonCodes";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { fakeAccountServer } from "../../test/fakeAccount";
import { fakeLimits } from "../../test/fixtures/limits";
import { anyDealerOnboarding } from "../../test/fixtures/onboarding";
import { fakeSettings } from "../../test/fixtures/settings";
import { fakeDealer, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { appSettled } from "../../test/settled";
import { viewAsEndedState } from "../viewas/viewAsEnded";
import { DealerLayout } from "./DealerLayout";
import { inviteFailedState } from "./inviteState";

const lakesideId = fakeTenantId(7);
const brooksideId = fakeTenantId(8);
const adminUserId = "00000000-0000-4000-8000-0000000000d1";
const today = fakeServerNow;

function lakeside(overrides: Partial<TenantDetail> = {}): TenantDetail {
  return tenantDetail({ id: lakesideId, name: "Lakeside Fictional Motors", ...overrides });
}

function signIn() {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...anyDealerOnboarding()); // the texting tab, which a dealer's page opens on
}

function open(route: string, extra?: ReactNode) {
  return renderApp(route, extra, { routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={today} />) });
}

/** Opens the dealer's page with a fake of the dealer's endpoints, and waits for the header. */
async function openDealer(tenant: TenantDetail = lakeside(), route = paths.dealer(tenant.id), extra?: ReactNode) {
  signIn();
  const fake = fakeDealer(tenant);
  server.use(...fake.handlers);
  server.use(...fakeLimits(tenant.id).handlers); // the contract limits tab reads its limits
  server.use(...fakeSettings(tenant.id).handlers); // the settings tab reads its settings and lead sources
  const app = open(route, extra);
  await screen.findByRole("heading", { level: 1, name: tenant.name });
  return { app, fake };
}

const changeStatus = () => screen.getByRole("button", { name: "Change status" });
const dialog = () => screen.getByRole("dialog");
const toasts = async () => within(await screen.findByRole("region", { name: "Notifications" }));

/** Waits until the dialog has read the dealer again (its confirm button stops waiting). */
async function settled(box: HTMLElement) {
  await waitFor(() => {
    expect(within(box).queryAllByRole("button").filter((b) => b.getAttribute("aria-disabled") === "true")).toEqual([]);
  });
  return box;
}

async function choose(user: UserEvent, label: string) {
  await user.click(changeStatus());
  await user.click(screen.getByRole("button", { name: label }));
  return settled(await screen.findByRole("dialog"));
}

describe("DealerLayout", () => {
  it("Tabs_route_and_keep_the_dealer_header", async () => {
    const { app, fake } = await openDealer();
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerTexting(lakesideId));
    });
    const breadcrumb = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(breadcrumb).getByRole("link", { name: "Dealers" })).toHaveAttribute("href", paths.dealers);
    expect(within(breadcrumb).getByText("Lakeside Fictional Motors")).toHaveAttribute("aria-current", "page");
    expect(screen.getByText("Active")).toBeInTheDocument();
    expect(screen.getByText("2 stores")).toBeInTheDocument();

    const tabs = screen.getByRole("navigation", { name: "Dealer sections" });
    const links = within(tabs).getAllByRole("link");
    expect(links.map((link) => link.textContent)).toEqual(["Texting", "Email", "Contract limits", "Settings"]);
    expect(within(tabs).getByRole("link", { name: "Texting" })).toHaveAttribute("aria-current", "page");
    expect(within(tabs).getByRole("link", { name: "Settings" })).toHaveAttribute("href", paths.dealerSettings(lakesideId));
    await waitFor(() => {
      expect(document.title).toBe("Lakeside Fictional Motors · Texting · DealerDynamo");
    });
    expect(screen.getByRole("heading", { level: 2, name: "Texting" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    const user = userEvent.setup();
    await user.click(within(tabs).getByRole("link", { name: "Contract limits" }));
    await waitFor(() => {
      expect(app.location()).toBe(paths.dealerLimits(lakesideId));
    });
    expect(within(tabs).getByRole("link", { name: "Contract limits" })).toHaveAttribute("aria-current", "page");
    expect(within(tabs).getByRole("link", { name: "Texting" })).not.toHaveAttribute("aria-current");
    expect(screen.getByRole("heading", { level: 1, name: "Lakeside Fictional Motors" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "Contract limits" })).toBeInTheDocument();
    await waitFor(() => {
      expect(document.title).toBe("Lakeside Fictional Motors · Contract limits · DealerDynamo");
    });
    // Only the tab changed: focus goes to the tab's heading, not back to the dealer's name.
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 2, name: "Contract limits" })).toHaveFocus();
    });
    await user.click(within(tabs).getByRole("link", { name: "Email" }));
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 2, name: "Email" })).toHaveFocus();
    });
    // One read of the dealer, shared by the header and every tab.
    expect(fake.detailRequests()).toBe(1);
  });

  it("arriving at a dealer from elsewhere focuses the dealer's name once it has loaded", async () => {
    function GoToDealer() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate(paths.dealerEmail(lakesideId))}>
          Test open dealer
        </button>
      );
    }
    signIn();
    server.use(...fakeDealer(lakeside()).handlers);
    open(paths.dealers, <GoToDealer />);
    await userEvent.setup().click(await screen.findByRole("button", { name: "Test open dealer" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Lakeside Fictional Motors" });
    await waitFor(() => {
      expect(heading).toHaveFocus();
    });
  });

  it("shows the trial end in the header pill", async () => {
    await openDealer(lakeside({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }));
    expect(screen.getByText("Trial until 31 Dec 2026")).toBeInTheDocument();
  });

  it("Suspend_needs_a_reason_and_explains_the_effect", async () => {
    const { app, fake } = await openDealer();
    app.queryClient.setQueryData(["tenants", "list", { skip: 0 }], { total: 0, items: [], skip: 0 });
    const user = userEvent.setup();

    await user.click(changeStatus());
    expect(changeStatus()).toHaveAttribute("aria-expanded", "true");
    const menu = screen.getByRole("group", { name: "Change status" });
    expect(within(menu).getAllByRole("button").map((b) => b.textContent)).toEqual([
      "Suspend",
      "Set to Trial",
      "Set to Active again",
      "Close",
    ]);
    await user.click(within(menu).getByRole("button", { name: "Suspend" }));
    const box = within(await settled(await screen.findByRole("dialog")));
    expect(box.getByRole("heading", { name: "Suspend dealer" })).toBeInTheDocument();
    expect(box.getByText(/locked out/)).toBeInTheDocument();
    expect(box.getByText(/STOP/)).toBeInTheDocument();
    expect(box.getByText(/campaigns pause/i)).toBeInTheDocument();
    expect(box.getByText(/New leads are kept/)).toBeInTheDocument();
    expect(box.getByText("0 of 500 characters")).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(box.getByRole("button", { name: "Suspend dealer" }));
    expect(await box.findByText("Enter a reason.")).toBeInTheDocument();
    expect(fake.statusBodies).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();

    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Unpaid invoices");
    expect(box.getByText("15 of 500 characters")).toBeInTheDocument();
    await user.click(box.getByRole("button", { name: "Suspend dealer" }));

    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(fake.statusBodies).toEqual([{ status: "Suspended", reason: "Unpaid invoices" }]);
    expect(await (await toasts()).findByText("Lakeside Fictional Motors is now suspended.")).toBeInTheDocument();
    await waitFor(() => {
      expect(changeStatus()).toHaveFocus();
    });
    expect(await screen.findByText("Suspended")).toBeInTheDocument();
    // The dealer and the lists are refreshed (reads: the page, the dialog's check on opening, after the change).
    await waitFor(() => {
      expect(fake.detailRequests()).toBe(3);
    });
    expect(app.queryClient.getQueryState(["tenants", "list", { skip: 0 }])?.isInvalidated).toBe(true);
  });

  it("announces the characters left only when few remain", async () => {
    await openDealer();
    const user = userEvent.setup();
    const box = within(await choose(user, "Suspend"));
    const reason = box.getByRole("textbox", { name: /Reason/ });
    const announcer = box.getByTestId("character-count-announcer");
    await user.click(reason);
    await user.paste("x".repeat(440));
    expect(announcer).toHaveTextContent("");
    await user.type(reason, "x".repeat(10));
    expect(announcer).toHaveTextContent("50 characters left");
    await user.type(reason, "x");
    // Not every keystroke.
    expect(announcer).toHaveTextContent("50 characters left");
    await user.paste("x".repeat(60));
    expect(box.getByText("511 of 500 characters")).toBeInTheDocument();
    expect(announcer).toHaveTextContent("11 characters too many");
  });

  it("Trial_needs_a_future_date_and_prefills_the_current_one", async () => {
    const { fake } = await openDealer(lakeside({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }));
    const user = userEvent.setup();
    const box = within(await choose(user, "Change trial end date"));
    const date = box.getByLabelText(/Trial end date/);
    expect(date).toHaveValue("2026-12-31");
    expect(date).toHaveAttribute("type", "date");
    // The viewer's local tomorrow (the test's today is 10 Dec in New York).
    expect(date).toHaveAttribute("min", "2026-12-11");
    expect(box.getByText(/Leave it empty for no end date. Emptying it removes the current end date, 31 Dec 2026./)).toBeInTheDocument();
    expect(box.getByText(/Nothing happens automatically when the end date passes/)).toBeInTheDocument();

    await user.clear(date);
    await user.type(date, "2026-12-10");
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Extended pilot");
    await user.click(box.getByRole("button", { name: "Save trial end date" }));
    expect(await box.findByText("Choose a day after today, or leave it empty.")).toBeInTheDocument();
    expect(fake.statusBodies).toHaveLength(0);

    await user.clear(date);
    await user.type(date, "2027-01-15");
    await user.click(box.getByRole("button", { name: "Save trial end date" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(fake.statusBodies).toEqual([{ status: "Trial", reason: "Extended pilot", trialEndsAt: "2027-01-15T23:59:59Z" }]);
    expect(await (await toasts()).findByText("Lakeside Fictional Motors is now on trial until 15 Jan 2027.")).toBeInTheDocument();
    expect(await screen.findByText("Trial until 15 Jan 2027")).toBeInTheDocument();
  });

  it("an empty trial end clears the date", async () => {
    const { fake } = await openDealer(lakeside({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }));
    const user = userEvent.setup();
    const box = within(await choose(user, "Change trial end date"));
    await user.clear(box.getByLabelText(/Trial end date/));
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "No fixed end");
    await user.click(box.getByRole("button", { name: "Save trial end date" }));
    await waitFor(() => {
      expect(fake.statusBodies).toEqual([{ status: "Trial", reason: "No fixed end", trialEndsAt: null }]);
    });
    expect(await (await toasts()).findByText("Lakeside Fictional Motors is now on trial with no end date.")).toBeInTheDocument();
  });

  it("setting a suspended dealer to trial starts with no date and says the held leads are released", async () => {
    await openDealer(lakeside({ status: "Suspended" }));
    const user = userEvent.setup();
    const box = within(await choose(user, "Set to Trial"));
    expect(box.getByLabelText(/Trial end date/)).toHaveValue("");
    expect(box.getByText(/in the order they arrived/)).toBeInTheDocument();
    expect(box.getByRole("button", { name: "Set to Trial" })).toBeInTheDocument();
  });

  it("Close_requires_typing_the_name", async () => {
    const { fake } = await openDealer();
    const user = userEvent.setup();
    const box = within(await choose(user, "Close"));
    expect(box.getByRole("heading", { name: "Close dealer" })).toBeInTheDocument();
    expect(box.getByText(/cannot be undone/)).toBeInTheDocument();
    const confirm = box.getByRole("button", { name: "Close dealer" });
    expect(confirm).toBeDisabled();

    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Dealer left");
    const name = box.getByRole("textbox", { name: /Type the dealer's name/ });
    await user.type(name, "lakeside fictional motors");
    expect(confirm).toBeDisabled();
    await user.clear(name);
    await user.type(name, "Lakeside Fictional Motors");
    expect(confirm).toBeEnabled();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.click(confirm);

    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(fake.statusBodies).toEqual([{ status: "Closed", reason: "Dealer left" }]);
    expect(await (await toasts()).findByText("Lakeside Fictional Motors is now closed.")).toBeInTheDocument();
    expect(await screen.findByText("This dealer is closed")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Change status" })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
    });
  });

  it("Closed_dealer_is_read_only_with_no_status_menu", async () => {
    await openDealer(lakeside({ status: "Closed" }));
    expect(screen.getByText("This dealer is closed")).toBeInTheDocument();
    expect(screen.getByText(/Closing cannot be undone/)).toBeInTheDocument();
    expect(screen.getByText("Closed")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Change status" })).not.toBeInTheDocument();
    // The texting tab says so once its reads are in.
    expect(await screen.findByText(/nothing on this tab can be changed/i)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("Refusal_shows_reason_and_keeps_the_dialog_open", async () => {
    const { fake } = await openDealer();
    const user = userEvent.setup();
    const box = within(await choose(user, "Suspend"));
    // Someone else closed the dealer after the page was loaded.
    fake.setTenant(lakeside({ status: "Closed" }));
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Unpaid invoices");
    await user.click(box.getByRole("button", { name: "Suspend dealer" }));

    const alert = await box.findByRole("alert");
    expect(alert).toHaveTextContent("The status was not changed.");
    expect(alert).toHaveTextContent(describeReason("tenant-closed").title);
    expect(alert).toHaveTextContent("Code for support: tenant-closed");
    expect(dialog()).toBeInTheDocument();
    expect(box.getByRole("textbox", { name: /Reason/ })).toHaveValue("Unpaid invoices");
    expect(screen.queryByRole("region", { name: "Notifications" })?.textContent ?? "").not.toMatch(/suspended/);
    expect(await axe(document.body)).toHaveNoViolations();
    // The dealer is refreshed, so the page behind becomes read-only.
    expect(await screen.findByText("This dealer is closed")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Change status" })).not.toBeInTheDocument();
    // Nothing more can be confirmed: only Cancel (and Close) are left.
    await waitFor(() => {
      expect(box.queryByRole("button", { name: "Suspend dealer" })).not.toBeInTheDocument();
    });
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(box.getByRole("button", { name: "Cancel" }));
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
    });
  });

  it("a failure without an answer says nothing was confirmed and is not retried", async () => {
    const { app, fake } = await openDealer();
    const invalidate = vi.spyOn(app.queryClient, "invalidateQueries");
    fake.answerStatusWith(() => HttpResponse.error());
    const user = userEvent.setup();
    const box = within(await choose(user, "Suspend"));
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Unpaid invoices");
    await user.click(box.getByRole("button", { name: "Suspend dealer" }));
    const alert = await box.findByRole("alert");
    expect(alert).toHaveTextContent("We could not confirm whether the status changed.");
    expect(fake.statusBodies).toHaveLength(1);
    expect(box.getByRole("textbox", { name: /Reason/ })).toHaveValue("Unpaid invoices");
    // The dealer is read again, so the page shows its real status (page, dialog's check, after the failure); the lists too (D-m5).
    await waitFor(() => {
      expect(fake.detailRequests()).toBe(3);
    });
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ["tenants"] });
    // The dialog's own check read only the dealer (D-m1).
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ["tenants", "detail", lakesideId], exact: true });
  });

  it("a failure that ends after the page was left is reported in a toast", async () => {
    function Leave() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate(paths.dealers)}>
          Test leave
        </button>
      );
    }
    signIn();
    const fake = fakeDealer(lakeside(), { statusDelay: 300 });
    fake.answerStatusWith(() => problemResponse(403, "forbidden", "Forbidden."));
    server.use(...fake.handlers);
    open(paths.dealer(lakesideId), <Leave />);
    await screen.findByRole("heading", { level: 1, name: "Lakeside Fictional Motors" });
    const user = userEvent.setup();
    const box = within(await choose(user, "Suspend"));
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Unpaid invoices");
    await user.click(box.getByRole("button", { name: "Suspend dealer" }));
    // The dialog is modal, so this stands in for the browser's Back button.
    fireEvent.click(screen.getByText("Test leave"));
    await screen.findByRole("heading", { level: 1, name: "Dealers" });
    const region = within(await screen.findByRole("region", { name: "Notifications" }));
    expect(await region.findByText("The status of Lakeside Fictional Motors was not changed.")).toBeInTheDocument();
  });

  it("a field refusal from the server goes on the field", async () => {
    const { fake } = await openDealer(lakeside({ status: "Suspended" }));
    fake.answerStatusWith(() =>
      problemResponse(400, "validation-failed", "The request is not valid.", { errors: { trialEndsAt: "Must be in the future." } }),
    );
    const user = userEvent.setup();
    const box = within(await choose(user, "Set to Trial"));
    await user.type(box.getByLabelText(/Trial end date/), "2026-12-20");
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Pilot");
    await user.click(box.getByRole("button", { name: "Set to Trial" }));
    expect(await box.findByText("Choose a day after today, or leave it empty.")).toBeInTheDocument();
    expect(box.getByRole("alert")).toHaveTextContent("The status was not changed.");
  });

  it("is busy while saving and cannot be dismissed", async () => {
    signIn();
    const fake = fakeDealer(lakeside(), { statusDelay: 200 });
    server.use(...fake.handlers);
    open(paths.dealer(lakesideId));
    await screen.findByRole("heading", { level: 1, name: "Lakeside Fictional Motors" });
    const user = userEvent.setup();
    const box = within(await choose(user, "Set to Trial"));
    await user.type(box.getByLabelText(/Trial end date/), "2027-01-15");
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Pilot");
    await user.click(box.getByRole("button", { name: "Set to Trial" }));
    expect(box.getByRole("button", { name: "Set to Trial" })).toHaveAttribute("aria-disabled", "true");
    // A second press, and Enter in the date field (a form's only text-like input submits it), send nothing more.
    await user.click(box.getByRole("button", { name: "Set to Trial" }));
    await user.type(box.getByLabelText(/Trial end date/), "{Enter}");
    await user.keyboard("{Escape}");
    expect(dialog()).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(fake.statusBodies).toHaveLength(1);
  });

  it("the status menu closes when focus leaves it", async () => {
    await openDealer();
    const user = userEvent.setup();
    await user.click(changeStatus());
    // Tab through the four items and out of the menu.
    for (let i = 0; i < 5; i += 1) await user.tab();
    expect(screen.queryByRole("group", { name: "Change status" })).not.toBeInTheDocument();
    expect(changeStatus()).toHaveAttribute("aria-expanded", "false");
  });

  it("the status menu stays open when focus goes to nothing (a mouse click in Safari does not focus the button)", async () => {
    await openDealer();
    const user = userEvent.setup();
    await user.click(changeStatus());
    act(() => {
      changeStatus().blur();
    });
    expect(screen.getByRole("group", { name: "Change status" })).toBeInTheDocument();
  });

  it("the status menu closes with Escape and gives focus back to its button", async () => {
    await openDealer();
    const user = userEvent.setup();
    await user.click(changeStatus());
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("group", { name: "Change status" })).not.toBeInTheDocument();
    expect(changeStatus()).toHaveAttribute("aria-expanded", "false");
    expect(changeStatus()).toHaveFocus();
  });

  it.each([
    ["Active", "Set to Trial", "Set to Trial", "Set to Trial", /stays on Trial until you change the status/],
    ["Suspended", "Reactivate", "Reactivate dealer", "Reactivate dealer", /in the order they arrived/],
    ["Trial", "Make Active", "Make Active", "Make dealer Active", /marked Active instead of Trial/],
    ["Active", "Set to Active again", "Set to Active again", "Set to Active again", /starts releasing the held leads again/],
  ] as const)("from %s, %s opens its own dialog", async (status, item, title, confirm, effect) => {
    await openDealer(lakeside({ status }));
    const user = userEvent.setup();
    const box = within(await choose(user, item));
    expect(box.getByRole("heading", { name: title })).toBeInTheDocument();
    expect(box.getByRole("button", { name: confirm })).toBeInTheDocument();
    expect(box.getByText(effect)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("setting Active again says held leads are being released again", async () => {
    const { fake } = await openDealer();
    const user = userEvent.setup();
    const box = within(await choose(user, "Set to Active again"));
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Held leads did not appear");
    await user.click(box.getByRole("button", { name: "Set to Active again" }));
    expect(await (await toasts()).findByText("Held leads for Lakeside Fictional Motors are being released again.")).toBeInTheDocument();
    expect(fake.statusBodies).toEqual([{ status: "Active", reason: "Held leads did not appear" }]);
  });

  it("reads the dealer again on opening, and needs a tick before sending when its status has changed", async () => {
    const { fake } = await openDealer(lakeside({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }));
    // Someone else suspended it since the page loaded: the page still shows Trial from its cache.
    fake.setTenant(lakeside({ status: "Suspended" }));
    const user = userEvent.setup();
    const box = within(await choose(user, "Change trial end date"));
    expect(await box.findByText("Lakeside Fictional Motors is now Suspended.")).toBeInTheDocument();
    // Announced politely through an announcer that was there before the notice.
    expect(box.getByTestId("status-dialog-announcer")).toHaveTextContent(
      "Lakeside Fictional Motors is now Suspended. Check that this change is still right.",
    );
    const tick = box.getByRole("checkbox", { name: "I have checked that this change is still right" });
    expect(tick).not.toBeChecked();
    expect(tick).toHaveAttribute("aria-required", "true");
    // Final review D-m2: the notice is said once, by the announcer (the banner is not a live region too).
    expect(box.queryByRole("status")).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Extended pilot");

    // Without the tick nothing is sent: not by a press, not by a double press, not by Enter twice in the date field.
    await user.click(box.getByRole("button", { name: "Set to Trial" }));
    expect(await box.findByText("Tick the box to confirm this change is still right.")).toBeInTheDocument();
    await waitFor(() => {
      expect(tick).toHaveFocus();
    });
    expect(tick).toHaveAccessibleDescription("Tick the box to confirm this change is still right.");
    await user.dblClick(box.getByRole("button", { name: "Set to Trial" }));
    await user.type(box.getByLabelText(/Trial end date/), "{Enter}{Enter}");
    await appSettled();
    expect(fake.statusBodies).toHaveLength(0);
    expect(await axe(document.body)).toHaveNoViolations();

    await user.click(tick);
    await user.click(box.getByRole("button", { name: "Set to Trial" }));
    await waitFor(() => {
      expect(fake.statusBodies).toEqual([{ status: "Trial", reason: "Extended pilot", trialEndsAt: "2026-12-31T23:59:59Z" }]);
    });
    // One read for the page, one for the dialog, one after the change: no storm.
    await waitFor(() => {
      expect(fake.detailRequests()).toBe(3);
    });
  });

  it("back on the status it opened for, the dialog sends on the next press without another tick", async () => {
    const { app, fake } = await openDealer(lakeside({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }));
    fake.setTenant(lakeside({ status: "Suspended" }));
    const user = userEvent.setup();
    const box = within(await choose(user, "Change trial end date"));
    await user.click(await box.findByRole("checkbox", { name: "I have checked that this change is still right" }));
    // It changes back (someone else again), and the page learns of it.
    fake.setTenant(lakeside({ status: "Trial", trialEndsAt: "2026-12-31T23:59:59Z" }));
    await app.queryClient.invalidateQueries({ queryKey: ["tenants", "detail"] });
    await waitFor(() => {
      expect(box.queryByRole("checkbox")).not.toBeInTheDocument();
    });
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Extended pilot");
    await user.click(box.getByRole("button", { name: "Save trial end date" }));
    await waitFor(() => {
      expect(fake.statusBodies).toHaveLength(1);
    });
  });

  it("says when the dealer's latest status could not be checked, and still lets the person continue", async () => {
    signIn();
    let failReads = false;
    const fake = fakeDealer(lakeside());
    server.use(http.get("/ops/tenants/:tenantId", () => (failReads ? HttpResponse.error() : undefined)), ...fake.handlers);
    open(paths.dealer(lakesideId));
    await screen.findByRole("heading", { level: 1, name: "Lakeside Fictional Motors" });
    failReads = true;
    const user = userEvent.setup();
    const box = within(await choose(user, "Suspend"));
    expect(await box.findByText("We could not check the dealer's latest status.", { selector: "p" })).toBeInTheDocument();
    expect(box.getByTestId("status-dialog-announcer")).toHaveTextContent("We could not check the dealer's latest status.");
    expect(await axe(document.body)).toHaveNoViolations();
    failReads = false;
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Unpaid invoices");
    await user.click(box.getByRole("button", { name: "Suspend dealer" }));
    await waitFor(() => {
      expect(fake.statusBodies).toHaveLength(1);
    });
  });

  it("found closed on opening, the dialog says so and offers only Cancel", async () => {
    const { fake } = await openDealer();
    fake.setTenant(lakeside({ status: "Closed" }));
    const user = userEvent.setup();
    const box = within(await choose(user, "Suspend"));
    // Said once by the dialog's announcer; the banner shows it without being a live region of its own.
    await waitFor(() => {
      expect(box.getByTestId("status-dialog-announcer")).toHaveTextContent("Lakeside Fictional Motors is now Closed, so its status can no longer change.");
    });
    expect(box.getAllByText("Lakeside Fictional Motors is now Closed, so its status can no longer change.")).toHaveLength(2);
    expect(box.queryByRole("status")).not.toBeInTheDocument();
    expect(box.queryByRole("button", { name: "Suspend dealer" })).not.toBeInTheDocument();
    expect(box.getByRole("button", { name: "Cancel" })).toBeInTheDocument();
    expect(box.getByRole("textbox", { name: /Reason/ })).toHaveAttribute("readonly");
    expect(await axe(document.body)).toHaveNoViolations();
    expect(fake.statusBodies).toHaveLength(0);
    expect(fake.detailRequests()).toBe(2);
  });

  it.each([
    ["Close", "name", /Type the dealer's name/],
    ["Set to Trial", "date", /Trial end date/],
  ] as const)("final after being found closed: Enter in the %s dialog's %s field sends nothing", async (item, _field, label) => {
    const { fake } = await openDealer();
    fake.setTenant(lakeside({ status: "Closed" }));
    const user = userEvent.setup();
    const box = within(await choose(user, item));
    await waitFor(() => {
      expect(box.getByTestId("status-dialog-announcer")).toHaveTextContent("Lakeside Fictional Motors is now Closed, so its status can no longer change.");
    });
    const input = box.getByLabelText(label);
    expect(input).toHaveAttribute("readonly");
    await user.type(input, "{Enter}{Enter}");
    await appSettled();
    expect(fake.statusBodies).toHaveLength(0);
  });

  it.each([
    ["Close", "Close dealer", /Type the dealer's name/],
    ["Set to Trial", "Set to Trial", /Trial end date/],
  ] as const)("final after a tenant-closed refusal: Enter in the %s dialog sends nothing more", async (item, confirm, label) => {
    const { fake } = await openDealer();
    const user = userEvent.setup();
    const box = within(await choose(user, item));
    fake.setTenant(lakeside({ status: "Closed" }));
    await user.type(box.getByRole("textbox", { name: /Reason/ }), "Leaving");
    if (item === "Close") await user.type(box.getByLabelText(label), "Lakeside Fictional Motors");
    else await user.type(box.getByLabelText(label), "2027-01-15");
    await user.click(box.getByRole("button", { name: confirm }));
    expect(await box.findByText(/Code for support: tenant-closed/)).toBeInTheDocument();
    await waitFor(() => {
      expect(box.queryByRole("button", { name: confirm })).not.toBeInTheDocument();
    });
    await user.type(box.getByLabelText(label), "{Enter}{Enter}");
    await appSettled();
    expect(fake.statusBodies).toHaveLength(1);
  });

  it("Unknown_dealer_shows_not_found", async () => {
    signIn();
    server.use(http.get("/ops/tenants/:tenantId", () => problemResponse(404, "not-found", "The tenant was not found.")));
    open(paths.dealer(lakesideId));
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("an address that is not a dealer id shows not found without asking the server", async () => {
    signIn();
    open("/dealers/not-a-dealer-id/texting");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeInTheDocument();
  });

  it("a server failure shows an error with Try again inside the shell", async () => {
    signIn();
    let fail = true;
    const fake = fakeDealer(lakeside());
    server.use(
      http.get("/ops/tenants/:tenantId", () => (fail ? problemResponse(503, "service-unavailable", "Unavailable.") : undefined)),
      ...fake.handlers,
    );
    open(paths.dealerEmail(lakesideId));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("The dealer could not be loaded");
    expect(screen.getByRole("navigation", { name: "Main menu" })).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
    fail = false;
    await userEvent.setup().click(within(alert).getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Lakeside Fictional Motors" })).toBeInTheDocument();
  });

  it("shows the invitation banner on every tab, and never for another dealer", async () => {
    function GoWithNews() {
      const navigate = useNavigate();
      return (
        <>
          <button
            type="button"
            onClick={() => void navigate(paths.dealer(lakesideId), { state: inviteFailedState(lakesideId, adminUserId) })}
          >
            Test open with news
          </button>
          <button type="button" onClick={() => void navigate(paths.dealerTexting(brooksideId))}>
            Test open another dealer
          </button>
        </>
      );
    }
    signIn();
    const fake = fakeDealer(lakeside());
    const other = fakeDealer(tenantDetail({ id: brooksideId, name: "Brookside Fictional Auto" }));
    server.use(...fake.handlers, ...other.handlers);
    const app = open(paths.dealers, <GoWithNews />);
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Test open with news" }));
    expect(await screen.findByText(/The dealer was created but the invitation email could not be sent/)).toBeInTheDocument();
    // Its own state is cleared, so a reload does not bring it back.
    await waitFor(() => {
      expect(app.locationState()).toBeNull();
    });

    await user.click(within(screen.getByRole("navigation", { name: "Dealer sections" })).getByRole("link", { name: "Email" }));
    await waitFor(() => {
      // The email wizard adds its selected step to the address (`?step=`).
      expect(app.location().split("?")[0]).toBe(paths.dealerEmail(lakesideId));
    });
    expect(screen.getByText(/The dealer was created but the invitation email could not be sent/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Test open another dealer" }));
    await screen.findByRole("heading", { level: 1, name: "Brookside Fictional Auto" });
    expect(screen.queryByText(/The dealer was created but the invitation email could not be sent/)).not.toBeInTheDocument();
  });

  it("The_view_as_ended_notice_resets_for_another_dealer_with_no_duplicate_key_warning", async () => {
    const errors = vi.spyOn(console, "error");
    try {
      function GoWithEnded() {
        const navigate = useNavigate();
        return (
          <>
            <button type="button" onClick={() => void navigate(paths.dealer(lakesideId), { state: viewAsEndedState("impersonation-expired") })}>
              Test open after the view ended
            </button>
            <button type="button" onClick={() => void navigate(paths.dealerTexting(brooksideId))}>
              Test open another dealer
            </button>
          </>
        );
      }
      signIn();
      const fake = fakeDealer(lakeside());
      const other = fakeDealer(tenantDetail({ id: brooksideId, name: "Brookside Fictional Auto" }));
      server.use(...fake.handlers, ...other.handlers);
      open(paths.dealers, <GoWithEnded />);
      const user = userEvent.setup();
      await user.click(await screen.findByRole("button", { name: "Test open after the view ended" }));
      expect(await screen.findByText("Viewing as Lakeside Fictional Motors has ended because its time ran out.")).toBeInTheDocument();

      await user.click(screen.getByRole("button", { name: "Test open another dealer" }));
      await screen.findByRole("heading", { level: 1, name: "Brookside Fictional Auto" });
      expect(screen.queryByText(/^Viewing as .* has ended/)).not.toBeInTheDocument();
      await appSettled();
      // React reports siblings that share a key with console.error ("Encountered two children with the same key").
      const duplicateKeys = errors.mock.calls.filter((call) => call.some((part) => typeof part === "string" && /same key/.test(part)));
      expect(duplicateKeys).toEqual([]);
    } finally {
      errors.mockRestore();
    }
  });
});
