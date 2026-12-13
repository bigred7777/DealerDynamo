import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths, routePatterns } from "../../app/paths";
import { routes } from "../../app/routes";
import { fakeAccountServer } from "../../test/fakeAccount";
import { anyDealerOnboarding } from "../../test/fixtures/onboarding";
import { fakeDealer, fakeServerNow, fakeTenantId, tenantDetail, type TenantDetail } from "../../test/fixtures/tenants";
import { problemResponse } from "../../test/handlers";
import { renderApp } from "../../test/renderApp";
import { withRouteElement } from "../../test/routeTable";
import { server } from "../../test/server";
import { DealerLayout } from "./DealerLayout";

const lakesideId = fakeTenantId(7);
const avaId = "00000000-0000-4000-8000-0000000000a1";
const benId = "00000000-0000-4000-8000-0000000000b2";

function lakeside(overrides: Partial<TenantDetail> = {}): TenantDetail {
  return tenantDetail({
    id: lakesideId,
    name: "Lakeside Fictional Motors",
    pendingAdministrators: [
      { userId: avaId, displayName: "Ava Example" },
      { userId: benId, displayName: "Ben Example" },
    ],
    ...overrides,
  });
}

/** A fake of POST /ops/tenants/{tenantId}/users/{userId}/invite answering each call with the next answer (the last one repeats). */
function fakeResend(...answers: (() => Response | Promise<Response>)[]) {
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

async function openDealer(tenant: TenantDetail = lakeside()) {
  server.use(...fakeAccountServer({ kind: "staff", session: "full" }).handlers);
  server.use(...anyDealerOnboarding());
  server.use(...fakeDealer(tenant).handlers);
  const app = renderApp(paths.dealerTexting(tenant.id), undefined, {
    routes: withRouteElement(routes, routePatterns.dealer, <DealerLayout today={fakeServerNow} />),
  });
  await screen.findByRole("heading", { level: 1, name: tenant.name });
  return app;
}

const section = () => screen.getByRole("region", { name: "Administrator invitations" });
const sendFor = (name: string) => within(section()).getByRole("button", { name: `Send invitation again, ${name}` });

/** The row of one person: the list item holding their sentence. */
function rowOf(name: string) {
  return within(section()).getByText(`${name} has not accepted the invitation yet.`).closest("li") as HTMLElement;
}

describe("AdministratorInvitations", () => {
  it("lists each administrator who has not accepted, with a send button each, and passes axe", async () => {
    await openDealer();
    expect(within(section()).getByRole("heading", { level: 2, name: "Administrator invitations" })).toBeInTheDocument();
    expect(within(section()).getAllByRole("listitem").map((item) => item.querySelector("p")?.textContent)).toEqual([
      "Ava Example has not accepted the invitation yet.",
      "Ben Example has not accepted the invitation yet.",
    ]);
    // The visible words lead the accessible name.
    expect(sendFor("Ava Example")).toHaveTextContent(/^Send invitation again/);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("is not shown when no administrator is waiting", async () => {
    await openDealer(lakeside({ pendingAdministrators: [] }));
    expect(screen.queryByRole("region", { name: "Administrator invitations" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Send invitation again/ })).not.toBeInTheDocument();
  });

  it("is not shown for a Closed dealer, whose page says nothing can be changed", async () => {
    await openDealer(lakeside({ status: "Closed" }));
    expect(screen.getByText("This dealer is closed")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Administrator invitations" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Send invitation again/ })).not.toBeInTheDocument();
    expect(screen.queryByText(/has not accepted the invitation yet/)).not.toBeInTheDocument();
  });

  it("sends for that person once, says so in place and moves focus to the words", async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const calls = fakeResend(async () => {
      await gate;
      return new HttpResponse(null, { status: 204 });
    });
    await openDealer();
    const user = userEvent.setup();
    await user.click(sendFor("Ben Example"));
    await user.click(sendFor("Ben Example"));
    release();
    const words = await within(rowOf("Ben Example")).findByText(
      "The invitation was sent to Ben Example again. The earlier link no longer works.",
    );
    await waitFor(() => {
      expect(words.parentElement).toHaveFocus();
    });
    expect(calls).toEqual([`${lakesideId}/${benId}`]);
    // The button stays: the invitation can be sent again later; Ava's row is untouched.
    expect(sendFor("Ben Example")).toBeInTheDocument();
    expect(within(rowOf("Ava Example")).queryByText(/The invitation was sent/)).not.toBeInTheDocument();
  });

  it("says the email could not be sent when the provider fails (502)", async () => {
    fakeResend(() => problemResponse(502, "invite-email-failed", "The invite email could not be sent."));
    await openDealer();
    await userEvent.setup().click(sendFor("Ava Example"));
    const words = await within(rowOf("Ava Example")).findByText(
      "A new invitation was made, but the email could not be sent. Try again later.",
    );
    await waitFor(() => {
      expect(words.parentElement).toHaveFocus();
    });
    expect(sendFor("Ava Example")).toBeInTheDocument();
  });

  it("says the person is no longer waiting (409: accepted or withdrawn meanwhile) and takes the button away", async () => {
    fakeResend(() => problemResponse(409, "conflict", "The user is not awaiting an invite."));
    await openDealer();
    await userEvent.setup().click(sendFor("Ava Example"));
    const words = await within(rowOf("Ava Example")).findByText("Ava Example is no longer waiting for an invitation.");
    await waitFor(() => {
      expect(words.parentElement).toHaveFocus();
    });
    expect(within(section()).queryByRole("button", { name: "Send invitation again, Ava Example" })).not.toBeInTheDocument();
    expect(sendFor("Ben Example")).toBeInTheDocument();
  });

  it("says the dealer's people are being changed (503)", async () => {
    fakeResend(() => problemResponse(503, "service-unavailable", "The dealer's people are being changed right now."));
    await openDealer();
    await userEvent.setup().click(sendFor("Ava Example"));
    const words = await within(rowOf("Ava Example")).findByText(
      "The dealer's people are being changed right now. Try again in a moment.",
    );
    await waitFor(() => {
      expect(words.parentElement).toHaveFocus();
    });
    expect(sendFor("Ava Example")).toBeInTheDocument();
  });

  it("uses the console's usual failure wording for anything else, and the same words twice still take focus", async () => {
    fakeResend(() => problemResponse(404, "not-found", "The tenant or record was not found."));
    await openDealer();
    const user = userEvent.setup();
    await user.click(sendFor("Ava Example"));
    const row = rowOf("Ava Example");
    expect(await within(row).findByText("The invitation was not sent again.")).toBeInTheDocument();
    expect(within(row).getByText("The tenant or record was not found.")).toBeInTheDocument();
    await waitFor(() => {
      expect(within(row).getByText("The invitation was not sent again.").parentElement).toHaveFocus();
    });
    await user.click(sendFor("Ava Example"));
    await waitFor(() => {
      expect(within(row).getByText("The invitation was not sent again.").parentElement).toHaveFocus();
    });
  });
});
