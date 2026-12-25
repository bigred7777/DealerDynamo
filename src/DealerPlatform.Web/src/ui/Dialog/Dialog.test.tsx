import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { ToastProvider } from "../Toast/Toast";
import { useToast } from "../Toast/useToast";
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

/** The element behind the dialog that covers the page: the dialog's parent. */
function backdrop(): HTMLElement {
  const parent = screen.getByRole("dialog").parentElement;
  if (parent === null) throw new Error("The dialog has no parent element.");
  return parent;
}

function ToastingDialog({ onClose }: { onClose: () => void }) {
  const toast = useToast();
  return (
    <main>
      <Dialog title="Change a limit" onClose={onClose} footer={null}>
        <Button
          variant="secondary"
          onClick={() => {
            toast.show("Something happened elsewhere.");
          }}
        >
          Show toast
        </Button>
      </Dialog>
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
    await user.click(backdrop());
    const close = screen.getByRole("button", { name: "Close" });
    // aria-disabled, never native disabled: a keyboard user on Close keeps focus there while the work runs.
    expect(close).toHaveAttribute("aria-disabled", "true");
    expect(close).not.toBeDisabled();
    close.focus();
    expect(close).toHaveFocus();
    await user.click(close);
    await user.keyboard("{Enter}");
    expect(close).toHaveFocus();
    expect(onClose).not.toHaveBeenCalled();
    expect(dialog).toBeInTheDocument();
  });

  it("closes on a click outside it when not busy", async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 });
    const onClose = vi.fn();
    render(<SuspendExample onClose={onClose} />);
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    await screen.findByRole("dialog");
    await user.click(backdrop());
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("hides the page behind it from assistive technology while open, and not after", async () => {
    const user = userEvent.setup();
    render(<SuspendExample />);
    const before = screen.getByRole("button", { name: "Before" });
    const trigger = screen.getByRole("button", { name: "Suspend" });
    await user.click(trigger);
    await screen.findByRole("dialog");
    // Radix's hideOthers marks everything outside the dialog aria-hidden, except live regions (and so their ancestors, whose other
    // children it hides one by one). Each Button's live region keeps <main> itself unmarked, so check the content, not <main>.
    expect(before.closest("[aria-hidden='true']")).not.toBeNull();
    expect(trigger.closest("[aria-hidden='true']")).not.toBeNull();
    expect(screen.queryByRole("button", { name: "Before" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Suspend" })).not.toBeInTheDocument();

    await user.keyboard("{Escape}");
    await waitFor(() => {
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    });
    expect(document.querySelectorAll("[data-aria-hidden]")).toHaveLength(0);
    expect(screen.getByRole("button", { name: "Before" })).toBe(before);
    expect(screen.getByRole("button", { name: "Suspend" })).toBe(trigger);
  });

  it("does not treat a click on a toast as a click outside", async () => {
    const user = userEvent.setup({ pointerEventsCheck: 0 });
    const onClose = vi.fn();
    render(
      <ToastProvider>
        <ToastingDialog onClose={onClose} />
      </ToastProvider>,
    );
    await user.click(await screen.findByRole("button", { name: "Show toast" }));
    // The toast list is aria-hidden while the modal is open (only the live region stays exposed), so find it by its marker.
    const region = document.querySelector<HTMLElement>("[data-toast-region]");
    expect(region).not.toBeNull();
    await user.click(within(region as HTMLElement).getByText("Something happened elsewhere."));
    expect(onClose).not.toHaveBeenCalled();
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    // A real click outside still closes it.
    await user.click(backdrop());
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it.each([1, 2, 3])("stays open when one of %i toasts is closed over it", async (n) => {
    const user = userEvent.setup({ pointerEventsCheck: 0 });
    const onClose = vi.fn();
    render(
      <ToastProvider>
        <ToastingDialog onClose={onClose} />
      </ToastProvider>,
    );
    for (let i = 0; i < n; i += 1) await user.click(await screen.findByRole("button", { name: "Show toast" }));
    const items = () => [...document.querySelectorAll<HTMLElement>("[data-toast-id]")];
    expect(items()).toHaveLength(n);
    // The toast has left its list by the time Radix asks whether the click was outside.
    await user.click(within(items()[0] as HTMLElement).getByText("Close"));
    await waitFor(() => {
      expect(items()).toHaveLength(n - 1);
    });
    expect(onClose).not.toHaveBeenCalled();
    expect(screen.getByRole("dialog")).toBeInTheDocument();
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

  it("Returns_focus_where_asked_when_that_is_on_the_page_else_to_the_opener", async () => {
    const user = userEvent.setup();
    function Asked({ there }: { there: boolean }) {
      const [open, setOpen] = useState(false);
      return (
        <main>
          {there && (
            <p tabIndex={-1} data-testid="notice">
              Done
            </p>
          )}
          <Button variant="secondary" onClick={() => { setOpen(true); }}>
            Open
          </Button>
          {open && (
            <Dialog
              title="Confirm"
              returnFocusTo={() => document.querySelector<HTMLElement>("[data-testid='notice']")}
              onClose={() => { setOpen(false); }}
              footer={null}
            />
          )}
        </main>
      );
    }
    const { unmount } = render(<Asked there />);
    await user.click(screen.getByRole("button", { name: "Open" }));
    await user.keyboard("{Escape}");
    await waitFor(() => { expect(screen.getByTestId("notice")).toHaveFocus(); });
    unmount();
    render(<Asked there={false} />);
    await user.click(screen.getByRole("button", { name: "Open" }));
    await user.keyboard("{Escape}");
    await waitFor(() => { expect(screen.getByRole("button", { name: "Open" })).toHaveFocus(); });
  });
});
