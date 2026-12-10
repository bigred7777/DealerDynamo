import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { MemoryRouter } from "react-router";
import { describe, expect, it } from "vitest";
import { PageTitleProvider } from "../../app/PageTitleProvider";
import { AuthLayout } from "./AuthLayout";

/** An auth page whose title follows what is typed (as a title built from loaded or entered text would), with a button per change. */
function Page({ initialStep }: { initialStep?: string }) {
  const [name, setName] = useState("");
  const [step, setStep] = useState(initialStep);
  return (
    <AuthLayout title={name === "" ? "Name the workspace" : `Name the workspace: ${name}`} step={step}>
      <label>
        Workspace name
        <input
          value={name}
          onChange={(event) => {
            setName(event.target.value);
          }}
        />
      </label>
      <button
        type="button"
        onClick={() => {
          setStep("next");
        }}
      >
        Next step
      </button>
    </AuthLayout>
  );
}

/** A later page of the app: something else was named first, so the first-page rule no longer applies. */
function renderAsLaterPage(initialStep?: string) {
  function Flow() {
    const [arrived, setArrived] = useState(false);
    return arrived ? (
      <Page {...(initialStep === undefined ? {} : { initialStep })} />
    ) : (
      <AuthLayout title="Sign in">
        <button
          type="button"
          onClick={() => {
            setArrived(true);
          }}
        >
          Go on
        </button>
      </AuthLayout>
    );
  }
  return render(
    <MemoryRouter>
      <PageTitleProvider>
        <Flow />
      </PageTitleProvider>
    </MemoryRouter>,
  );
}

describe("AuthLayout", () => {
  it("A change of title alone does not take focus out of an input", async () => {
    const user = userEvent.setup();
    renderAsLaterPage("form");
    await user.click(screen.getByRole("button", { name: "Go on" }));
    const input = screen.getByLabelText("Workspace name");

    await user.type(input, "North lot");

    // The title changed with every key, long after the app left its first page, and focus never moved.
    expect(screen.getByRole("heading", { level: 1, name: "Name the workspace: North lot" })).toBeInTheDocument();
    expect(document.title).toContain("Name the workspace: North lot");
    expect(input).toHaveFocus();
    expect(input).toHaveValue("North lot");
  });

  it("A change of step moves focus to the heading", async () => {
    const user = userEvent.setup();
    renderAsLaterPage("form");
    await user.click(screen.getByRole("button", { name: "Go on" }));
    await user.type(screen.getByLabelText("Workspace name"), "North lot");

    await user.click(screen.getByRole("button", { name: "Next step" }));

    expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
  });

  it("A first step given to a page that had none moves focus, even on the app's first page", async () => {
    const user = userEvent.setup();
    render(
      <MemoryRouter>
        <PageTitleProvider>
          <Page />
        </PageTitleProvider>
      </MemoryRouter>,
    );
    // A fresh load leaves focus alone.
    expect(document.body).toHaveFocus();

    await user.click(screen.getByRole("button", { name: "Next step" }));

    expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
  });

  it("A page that arrives later takes focus on its heading", async () => {
    const user = userEvent.setup();
    renderAsLaterPage();
    expect(document.body).toHaveFocus();

    await user.click(screen.getByRole("button", { name: "Go on" }));

    expect(screen.getByRole("heading", { level: 1, name: "Name the workspace" })).toHaveFocus();
  });
});
