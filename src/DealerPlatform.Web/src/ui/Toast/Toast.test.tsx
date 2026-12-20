import { act, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { Route, Routes } from "react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { renderWithProviders } from "../../test/render";
import { Button } from "../Button/Button";
import { ToastProvider, toastDuration } from "./Toast";
import { useToast } from "./useToast";

function Saver({ message = "Limit saved.", tone }: { message?: string; tone?: "good" | "bad" }) {
  const toast = useToast();
  return (
    <Button
      variant="primary"
      onClick={() => {
        toast.show(message, tone === undefined ? undefined : { tone });
      }}
    >
      Save
    </Button>
  );
}

/** The visible toast list. The live region holds a second, visually hidden copy of each message for screen readers. */
function visible() {
  return within(screen.getByRole("region", { name: "Notifications" }));
}

describe("Toast", () => {
  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it("announces messages through one polite, non-atomic live region that exists before the first toast and holds no buttons", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    const regions = screen.getAllByRole("status");
    expect(regions).toHaveLength(1);
    const live = regions[0] as HTMLElement;
    expect(live).toHaveAttribute("aria-live", "polite");
    expect(live).toHaveAttribute("aria-atomic", "false");
    expect(live).toBeEmptyDOMElement();

    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(live).toHaveTextContent("Limit saved.");
    const first = live.firstElementChild;
    expect(first).not.toBeNull();

    // A second toast adds one message node; the first is neither re-created nor re-read.
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(live.children).toHaveLength(2);
    expect(live.firstElementChild).toBe(first);
    expect(first?.isConnected).toBe(true);
    expect(within(live).queryByRole("button")).not.toBeInTheDocument();
    expect(screen.getAllByRole("status")).toHaveLength(1);
  });

  it("has no Notifications region while there are no toasts", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("region", { name: "Notifications" })).toBeInTheDocument();
    await user.click(visible().getByRole("button", { name: "Close" }));
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });

  it("shows the toasts with their Close buttons in a labelled region outside the live region", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    const region = screen.getByRole("region", { name: "Notifications" });
    expect(region).not.toHaveAttribute("aria-live");
    expect(region.closest("[aria-live]")).toBeNull();
    expect(within(region).getByText("Limit saved.")).toBeInTheDocument();
    expect(within(region).getByRole("button", { name: "Close" })).toBeInTheDocument();
  });

  it("removes the message from the live region when the toast goes", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.click(screen.getByRole("button", { name: "Close" }));
    expect(screen.getByRole("status")).toBeEmptyDOMElement();
  });

  it("returns focus to where it was when a focused toast is closed", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <main>
          <Saver />
        </main>
      </ToastProvider>,
    );
    const save = screen.getByRole("button", { name: "Save" });
    await user.click(save);
    await user.click(save);
    await user.tab();
    const [firstClose] = screen.getAllByRole("button", { name: "Close" });
    expect(firstClose).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(save).toHaveFocus();

    // Escape works the same way.
    await user.tab();
    expect(screen.getByRole("button", { name: "Close" })).toHaveFocus();
    await user.keyboard("{Escape}");
    expect(save).toHaveFocus();
  });

  it("falls back to main when there is nowhere to return focus to", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <main>
          <Saver />
        </main>
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    (document.activeElement as HTMLElement | null)?.blur();
    act(() => {
      screen.getByRole("button", { name: "Close" }).focus();
    });
    await user.keyboard("{Enter}");
    expect(screen.getByRole("main")).toHaveFocus();
  });

  it("dismisses itself after a while", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();
    act(() => {
      vi.advanceTimersByTime(toastDuration - 100);
    });
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();
    act(() => {
      vi.advanceTimersByTime(200);
    });
    // The last toast has gone, and the region with it.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });

  it("can be dismissed by keyboard, with its Close button or Escape", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.click(screen.getByRole("button", { name: "Save" }));
    const closes = screen.getAllByRole("button", { name: "Close" });
    expect(closes).toHaveLength(2);
    expect(closes[0]).toHaveAccessibleDescription("Limit saved.");

    (closes[0] as HTMLElement).focus();
    await user.keyboard("{Enter}");
    expect(visible().getAllByText("Limit saved.")).toHaveLength(1);

    screen.getByRole("button", { name: "Close" }).focus();
    await user.keyboard("{Escape}");
    // The last toast has gone, and the region with it.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });

  it("does not dismiss itself while the pointer or focus is on it", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    await user.hover(visible().getByText("Limit saved."));
    act(() => {
      vi.advanceTimersByTime(toastDuration * 3);
    });
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();

    act(() => {
      screen.getByRole("button", { name: "Close" }).focus();
    });
    await user.unhover(visible().getByText("Limit saved."));
    act(() => {
      vi.advanceTimersByTime(toastDuration * 3);
    });
    expect(visible().getByText("Limit saved.")).toBeInTheDocument();

    // Once both have left, the timer starts again.
    act(() => {
      screen.getByRole("button", { name: "Close" }).blur();
    });
    act(() => {
      vi.advanceTimersByTime(toastDuration + 100);
    });
    // The last toast has gone, and the region with it.
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
  });

  it("marks the tone in words as well as colour", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver message="The limit was not saved." tone="bad" />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("status")).toHaveTextContent("Problem: The limit was not saved.");
  });

  it("is available from renderWithProviders", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    renderWithProviders(<Saver />);
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(screen.getByRole("status")).toHaveTextContent("Limit saved.");
  });

  it("throws a clear error when used outside the provider", () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    expect(() => render(<Saver />)).toThrow(/ToastProvider/);
  });

  it("has no axe violations with toasts showing", async () => {
    vi.useRealTimers();
    const user = userEvent.setup();
    const { container } = render(
      <ToastProvider>
        <main>
          <Saver />
        </main>
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(await axe(container)).toHaveNoViolations();
  });

  describe("with a link", () => {
    /** Shows a toast that links to `to`; stays on screen whatever the page (outside the routes). */
    function LinkSaver({ to = "/crm/leads/1" }: { to?: string }) {
      const toast = useToast();
      return (
        <Button
          variant="primary"
          onClick={() => {
            toast.show("New lead assigned to you", { link: { label: "Open the lead", to } });
          }}
        >
          Save
        </Button>
      );
    }

    function linkApp(to?: string) {
      return renderWithProviders(
        <>
          <LinkSaver {...(to === undefined ? {} : { to })} />
          <Routes>
            <Route path="/" element={<h1>Test: start page</h1>} />
            <Route path="/crm/leads/1" element={<h1>Test: lead page</h1>} />
          </Routes>
        </>,
      );
    }

    it("renders the link after the message, outside the live region", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      linkApp();
      await user.click(screen.getByRole("button", { name: "Save" }));
      const link = visible().getByRole("link", { name: "Open the lead" });
      expect(link).toHaveAttribute("href", "/crm/leads/1");
      expect(link).toHaveAccessibleDescription("New lead assigned to you");
      const live = screen.getByRole("status");
      expect(live).toHaveTextContent(/^New lead assigned to you$/);
      expect(within(live).queryByRole("link")).not.toBeInTheDocument();
      // The link comes after the message and before Close.
      const item = visible().getByRole("listitem");
      expect(within(item).getAllByRole("link").concat(within(item).getAllByRole("button")).map((e) => e.textContent)).toEqual([
        "Open the lead",
        "Close",
      ]);
    });

    it("is reached by Tab before Close, and Escape closes the toast and puts focus back", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      linkApp();
      const save = screen.getByRole("button", { name: "Save" });
      await user.click(save);
      await user.tab();
      expect(visible().getByRole("link", { name: "Open the lead" })).toHaveFocus();
      await user.tab();
      expect(visible().getByRole("button", { name: "Close" })).toHaveFocus();
      await user.tab({ shift: true });
      await user.keyboard("{Escape}");
      expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
      expect(save).toHaveFocus();
    });

    it("following it to another page closes the toast without putting focus back", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      linkApp();
      const save = screen.getByRole("button", { name: "Save" });
      await user.click(save);
      await user.tab();
      await user.keyboard("{Enter}");
      expect(await screen.findByRole("heading", { name: "Test: lead page" })).toBeInTheDocument();
      expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
      // The new page takes focus (the app's frame moves it to the heading); it is not sent back to Save.
      expect(save).not.toHaveFocus();
    });

    it("following it to the page already shown closes the toast and puts focus back", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      linkApp("/");
      const save = screen.getByRole("button", { name: "Save" });
      await user.click(save);
      await user.tab();
      await user.keyboard("{Enter}");
      expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
      expect(save).toHaveFocus();
    });

    it("has no axe violations with a link showing", async () => {
      vi.useRealTimers();
      const user = userEvent.setup();
      const { container } = renderWithProviders(
        <main>
          <LinkSaver />
        </main>,
      );
      await user.click(screen.getByRole("button", { name: "Save" }));
      expect(await axe(container)).toHaveNoViolations();
    });
  });

  it("dismisses one toast by the number show gave", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    function Two() {
      const toast = useToast();
      const [ids, setIds] = useState<number[]>([]);
      return (
        <>
          <Button
            variant="primary"
            onClick={() => {
              setIds([toast.show("First saved."), toast.show("Second saved.")]);
            }}
          >
            Save both
          </Button>
          <Button
            variant="secondary"
            onClick={() => {
              toast.dismiss(ids[0] ?? 0);
            }}
          >
            Test: close the first
          </Button>
        </>
      );
    }
    render(
      <ToastProvider>
        <Two />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Save both" }));
    expect(visible().getAllByRole("listitem")).toHaveLength(2);
    await user.click(screen.getByRole("button", { name: "Test: close the first" }));
    expect(visible().getAllByRole("listitem")).toHaveLength(1);
    expect(visible().getByText("Second saved.")).toBeInTheDocument();
    // A number that has gone already changes nothing.
    await user.click(screen.getByRole("button", { name: "Test: close the first" }));
    expect(visible().getAllByRole("listitem")).toHaveLength(1);
  });
});
