import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { fakeAccountServer } from "../../test/fakeAccount";
import { problemResponse } from "../../test/handlers";
import { BackButton } from "../../test/BackButton";
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";

const resetToken = "test-reset-token";
const email = "reset.person@example.com";
const newPassword = "Test-Password-12";
const link = `/account/reset-password?email=${encodeURIComponent(email)}&token=${resetToken}`;

describe("ResetPasswordPage", () => {
  it("removes the token and address from the address bar, then sets the new password", async () => {
    const seen: { body: unknown; locationAtRequest: string }[] = [];
    const holder: { app?: ReturnType<typeof renderApp> } = {};
    // Records where the address bar was when the first request of any kind (the role check) went out.
    const firstRequestAt: string[] = [];
    server.use(
      http.all("*", () => {
        if (firstRequestAt.length === 0) firstRequestAt.push(holder.app?.location() ?? "not rendered yet");
      }),
      ...fakeAccountServer({ kind: "staff" }).handlers,
      http.post("/api/account/password/reset", async ({ request }) => {
        seen.push({ body: await request.json(), locationAtRequest: holder.app?.location() ?? "" });
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const app = renderApp(link, <BackButton />);
    holder.app = app;

    expect(await screen.findByRole("heading", { level: 1, name: "Choose a new password" })).toBeInTheDocument();
    // A fresh load leaves focus alone; the next step moves it to the heading.
    expect(document.body).toHaveFocus();
    expect(app.location()).toBe("/account/reset-password");
    expect(app.locations.filter((l) => l.includes(resetToken) || l.includes("reset.person"))).toHaveLength(1);
    expect(app.locations.at(-1)).not.toMatch(/token|email/);
    expect(screen.getByText(email)).toBeInTheDocument();
    expect(await axe(document.body)).toHaveNoViolations();

    // A replace, not a push: Back does not lead to the address with the token.
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Test back" }));
    expect(app.location()).toBe("/account/reset-password");
    await user.type(screen.getByLabelText(/^New password/), newPassword);
    await user.type(screen.getByLabelText(/^Type the new password again/), newPassword);
    await user.click(screen.getByRole("button", { name: "Change password" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Your password has been changed" })).toHaveFocus();
    expect(seen).toEqual([{ body: { email, token: resetToken, newPassword }, locationAtRequest: "/account/reset-password" }]);
    expect(screen.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/sign-in");
  });

  it("an expired link says so and offers a new one", async () => {
    server.use(
      ...fakeAccountServer({ kind: "staff" }).handlers,
      http.post("/api/account/password/reset", () => problemResponse(400, "invalid-token", "The reset link is not valid.")),
    );
    renderApp(link);
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText(/^New password/), newPassword);
    await user.type(screen.getByLabelText(/^Type the new password again/), newPassword);
    await user.click(screen.getByRole("button", { name: "Change password" }));

    expect(await screen.findByRole("heading", { level: 1, name: "This reset link does not work" })).toHaveFocus();
    expect(screen.getByRole("link", { name: "Ask for a new link" })).toHaveAttribute("href", "/account/forgot-password");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("a link without its token or address is refused before anything is sent", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    const app = renderApp(`/account/reset-password?token=${resetToken}`);
    expect(await screen.findByRole("heading", { level: 1, name: "This reset link does not work" })).toBeInTheDocument();
    expect(app.location()).toBe("/account/reset-password");
  });

  it("a rejected password shows the rules it missed and keeps the link usable", async () => {
    server.use(
      ...fakeAccountServer({ kind: "staff" }).handlers,
      http.post("/api/account/password/reset", () =>
        problemResponse(400, "password-rejected", "The password does not meet the requirements.", {
          errors: ["Passwords must have at least one uppercase ('A'-'Z')."],
        }),
      ),
    );
    renderApp(link);
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText(/^New password/), "test-password-12");
    await user.type(screen.getByLabelText(/^Type the new password again/), "test-password-12");
    await user.click(screen.getByRole("button", { name: "Change password" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Passwords must have at least one uppercase");
    expect(screen.getByRole("button", { name: "Change password" })).toBeInTheDocument();
  });
});
