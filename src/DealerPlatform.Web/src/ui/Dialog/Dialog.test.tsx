import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Dialog } from "./Dialog";

function SuspendExample({ busy = false, onClose }: { busy?: boolean; onClose?: () => void }) {
  const [open, setOpen] = useState(false);
  return (
    <main>
      <Button variant="secondary">Before</Button>
      <Button
        variant="danger"
        onClick={() => {
          setOpen(true);
        }}
      >
        Suspend
      </Button>
      {open && (
        <Dialog
          title="Suspend Example Motors?"
          description="They can't sign in, send messages or receive leads until reactivated."
          busy={busy}
          onClose={() => {
            onClose?.();
            setOpen(false);
          }}
          footer={
            <>
              <Button variant="secondary">Cancel</Button>
              <Button variant="danger">Suspend dealer</Button>
            </>
          }
        >
          <p>Body text</p>
        </Dialog>
      )}
    </main>
  );
}

describe("Dialog", () => {
  it("is a modal dialog named by its title and described by its description", async () => {
    const user = userEvent.setup();
    render(<SuspendExample />);
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    const dialog = await screen.findByRole("dialog", { name: "Suspend Example Motors?" });
    expect(dialog).toHaveAccessibleDescription("They can't sign in, send messages or receive leads until reactivated.");
    expect(dialog).toHaveTextContent("Body text");
    expect(screen.getByRole("heading", { name: "Suspend Example Motors?" })).toBeInTheDocument();
  });

  it("Dialog_traps_focus_and_restores_it", async () => {
    const user = userEvent.setup();
    render(<SuspendExample />);
    const trigger = screen.getByRole("button", { name: "Suspend" });
    await user.click(trigger);
    const dialog = await screen.findByRole("dialog");

    // Focus goes to the dialog itself, so screen readers start at its title.
    await waitFor(() => {
      expect(dialog).toHaveFocus();
    });

    // Tab cycles through the dialog's controls and never reaches the page behind it.
    const inside = [
      screen.getByRole("button", { name: "Close" }),
      screen.getByRole("button", { name: "Cancel" }),
      screen.getByRole("button", { name: "Suspend dealer" }),
    ];
    for (const control of inside) {
      await user.tab();
      expect(control).toHaveFocus();
    }
    await user.tab();
    expect(inside[0]).toHaveFocus();
    await user.tab({ shift: true });
    expect(inside[2]).toHaveFocus();

    // Escape closes it and focus goes back to the button that opened it.
    await user.keyboard("{Escape}");
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(trigger).toHaveFocus();
    });
  });

  it("closes from its Close button and calls onClose", async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(<SuspendExample onClose={onClose} />);
    const trigger = screen.getByRole("button", { name: "Suspend" });
    await user.click(trigger);
    await user.click(await screen.findByRole("button", { name: "Close" }));
    expect(onClose).toHaveBeenCalledTimes(1);
    await waitFor(() => {
      expect(trigger).toHaveFocus();
    });
  });

  // Radix sets pointer-events: none on the body while a modal is open; the backdrop's CSS turns them back on, but jsdom loads no CSS.
  it("does not close on Escape, outside click or Close while busy", async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 });
    const onClose = vi.fn();
    render(<SuspendExample busy onClose={onClose} />);
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    const dialog = await screen.findByRole("dialog");
    await user.keyboard("{Escape}");
    await user.click(screen.getByTestId("dialog-backdrop"));
    expect(screen.getByRole("button", { name: "Close" })).toBeDisabled();
    expect(onClose).not.toHaveBeenCalled();
    expect(dialog).toBeInTheDocument();
  });

  it("closes on a click outside it when not busy", async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 });
    const onClose = vi.fn();
    render(<SuspendExample onClose={onClose} />);
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    await screen.findByRole("dialog");
    await user.click(screen.getByTestId("dialog-backdrop"));
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("can be controlled with open", async () => {
    const onClose = vi.fn();
    const { rerender } = render(
      <Dialog open={false} title="Hidden" onClose={onClose} footer={null}>
        <p>Body</p>
      </Dialog>,
    );
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    rerender(
      <Dialog open title="Shown" onClose={onClose} footer={null}>
        <p>Body</p>
      </Dialog>,
    );
    expect(await screen.findByRole("dialog", { name: "Shown" })).toBeInTheDocument();
  });

  it("has no axe violations when open", async () => {
    const user = userEvent.setup();
    render(<SuspendExample />);
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    await screen.findByRole("dialog");
    expect(await axe(document.body)).toHaveNoViolations();
  });
});
