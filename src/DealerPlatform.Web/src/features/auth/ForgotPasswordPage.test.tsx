import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { fakeAccountServer } from "../../test/fakeAccount";
import { renderApp } from "../../test/renderApp";
import { server } from "../../test/server";

const confirmation = "If an account uses that email address, we have sent it a link to choose a new password.";

describe("ForgotPasswordPage", () => {
  it.each(["known.person@example.com", "nobody@example.com"])("shows the same confirmation for %s", async (email) => {
    const bodies: unknown[] = [];
    server.use(
      ...fakeAccountServer({ kind: "staff" }).handlers,
      http.post("/api/account/password/forgot", async ({ request }) => {
        bodies.push(await request.json());
        return new HttpResponse(null, { status: 202 });
      }),
    );
    renderApp("/account/forgot-password");

    expect(await screen.findByRole("heading", { level: 1, name: "Reset your password" })).toBeInTheDocument();
    // A fresh load leaves focus alone; the next step moves it to the heading.
    expect(document.body).toHaveFocus();
    expect(await axe(document.body)).toHaveNoViolations();
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/^Email address/), email);
    await user.click(screen.getByRole("button", { name: "Send reset link" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Check your email" })).toHaveFocus();
    expect(screen.getByText(confirmation)).toBeInTheDocument();
    expect(bodies).toEqual([{ email }]);
    expect(screen.getByRole("link", { name: "Back to sign in" })).toHaveAttribute("href", "/sign-in");
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("the sign-in page links here", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    renderApp("/sign-in");
    const user = userEvent.setup();
    await user.click(await screen.findByRole("link", { name: "Forgot your password?" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Reset your password" })).toBeInTheDocument();
  });
});
