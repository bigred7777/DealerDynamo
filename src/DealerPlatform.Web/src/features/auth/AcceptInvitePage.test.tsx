import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { paths } from "../../app/paths";
import { fakeAccountServer } from "../../test/fakeAccount";
import { problemResponse } from "../../test/handlers";
import { BackButton } from "../../test/BackButton";
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";

const inviteToken = "test-invite-token";
const newPassword = "Test-Password-12";

describe("AcceptInvitePage", () => {
  it("Invite_token_is_removed_from_the_address_bar", async () => {
    const seen: { body: unknown; locationAtRequest: string }[] = [];
    const holder: { app?: ReturnType<typeof renderApp> } = {};
    // Records where the address bar was when the first request of any kind (the role check) went out.
    const firstRequestAt: string[] = [];
    server.use(
      http.all("*", () => {
        if (firstRequestAt.length === 0) firstRequestAt.push(holder.app?.location() ?? "not rendered yet");
      }),
      ...fakeAccountServer({ kind: "dealerUser" }).handlers,
      http.post("/api/account/invites/accept", async ({ request }) => {
        seen.push({ body: await request.json(), locationAtRequest: holder.app?.location() ?? "" });
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const app = renderApp(`/account/accept-invite?token=${inviteToken}`, <BackButton />);
    holder.app = app;

    expect(await screen.findByRole("heading", { level: 1, name: "Set your password" })).toBeInTheDocument();
    // A fresh load leaves focus alone; the next step moves it to the heading.
    expect(document.body).toHaveFocus();
    // Gone from the address bar at once, by replacing the entry (not by adding one).
    expect(app.location()).toBe("/account/accept-invite");
    expect(app.locations.filter((l) => l.includes(inviteToken))).toEqual([`/account/accept-invite?token=${inviteToken}`]);
    expect(document.body.textContent).not.toContain(inviteToken);
    expect(firstRequestAt).toEqual(["/account/accept-invite"]);
    expect(await axe(document.body)).toHaveNoViolations();

    // A replace, not a push: Back does not lead to the address with the token.
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test back" }));
    expect(app.location()).toBe("/account/accept-invite");
    await user.type(screen.getByLabelText(/^New password/), newPassword);
    await user.type(screen.getByLabelText(/^Type the new password again/), newPassword);
    await user.click(screen.getByRole("button", { name: "Set password" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Your account is ready" })).toHaveFocus();
    expect(seen).toEqual([{ body: { token: inviteToken, password: newPassword }, locationAtRequest: "/account/accept-invite" }]);
    expect(screen.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/sign-in");
  });

  it("a missing token shows a plain message with a way to start again", async () => {
    server.use(...fakeAccountServer({ kind: "dealerUser" }).handlers);
    renderApp("/account/accept-invite");
    expect(await screen.findByRole("heading", { level: 1, name: "This invitation link does not work" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Go to sign in" })).toHaveAttribute("href", "/sign-in");
    expect(screen.queryByLabelText(/^New password/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("a refused token shows the same plain message", async () => {
    server.use(
      ...fakeAccountServer({ kind: "dealerUser" }).handlers,
      http.post("/api/account/invites/accept", () => problemResponse(400, "invalid-invite", "The invitation is not valid.")),
    );
    renderApp(`/account/accept-invite?token=${inviteToken}`);
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText(/^New password/), newPassword);
    await user.type(screen.getByLabelText(/^Type the new password again/), newPassword);
    await user.click(screen.getByRole("button", { name: "Set password" }));
    expect(await screen.findByRole("heading", { level: 1, name: "This invitation link does not work" })).toHaveFocus();
    expect(screen.getByText(/expired or was already used/)).toBeInTheDocument();
  });

  it("an email address that already has an account says so and moves focus to its heading", async () => {
    // Final review F-m9.
    server.use(
      ...fakeAccountServer({ kind: "dealerUser" }).handlers,
      http.post("/api/account/invites/accept", () => problemResponse(409, "email-in-use", "The email address is already in use.")),
    );
    renderApp(`/account/accept-invite?token=${inviteToken}`);
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText(/^New password/), newPassword);
    await user.type(screen.getByLabelText(/^Type the new password again/), newPassword);
    await user.click(screen.getByRole("button", { name: "Set password" }));
    expect(await screen.findByRole("heading", { level: 1, name: "You already have an account" })).toHaveFocus();
    expect(screen.getByRole("link", { name: "Go to sign in" })).toHaveAttribute("href", "/sign-in");
    expect(screen.getByRole("link", { name: "Reset your password" })).toHaveAttribute("href", paths.forgotPassword);
    expect(screen.queryByLabelText(/^New password/)).not.toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("a rejected password lists the rules it missed, and the passwords must match", async () => {
    server.use(
      ...fakeAccountServer({ kind: "dealerUser" }).handlers,
      http.post("/api/account/invites/accept", () =>
        problemResponse(400, "password-rejected", "The password does not meet the requirements.", {
          errors: ["Passwords must be at least 12 characters.", "Passwords must have at least one digit ('0'-'9')."],
        }),
      ),
    );
    renderApp(`/account/accept-invite?token=${inviteToken}`);
    const user = userEvent.setup();

    await user.type(await screen.findByLabelText(/^New password/), "short");
    await user.type(screen.getByLabelText(/^Type the new password again/), "different");
    await user.click(screen.getByRole("button", { name: "Set password" }));
    expect(await screen.findByText("The two passwords are not the same.")).toBeInTheDocument();

    await user.clear(screen.getByLabelText(/^Type the new password again/));
    await user.type(screen.getByLabelText(/^Type the new password again/), "short");
    await user.click(screen.getByRole("button", { name: "Set password" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Choose a different password.");
    expect(alert).toHaveTextContent("Passwords must be at least 12 characters.");
    expect(alert).toHaveTextContent("Passwords must have at least one digit");
    expect(screen.getByLabelText(/^New password/)).toHaveAttribute("autocomplete", "new-password");
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
