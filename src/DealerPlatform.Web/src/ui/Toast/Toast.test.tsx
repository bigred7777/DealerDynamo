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

    it("tells the caller of a plain press, and not of one that opens another tab", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      const followed = vi.fn();
      function Follower() {
        const toast = useToast();
        return (
          <Button
            variant="primary"
            onClick={() => {
              toast.show("Look here.", { link: { label: "Open it", to: "/there", onFollow: followed } });
            }}
          >
            Save
          </Button>
        );
      }
      renderWithProviders(<Follower />);
      const save = screen.getByRole("button", { name: "Save" });
      await user.click(save);
      await user.keyboard("{Control>}");
      await user.click(visible().getByRole("link", { name: "Open it" }));
      await user.keyboard("{/Control}");
      expect(followed).not.toHaveBeenCalled();
      await user.click(save);
      await user.click(visible().getByRole("link", { name: "Open it" }));
      expect(followed).toHaveBeenCalledTimes(1);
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

  describe("one that stays until it is closed", () => {
    function Both() {
      const toast = useToast();
      return (
        <main>
          <Button
            variant="primary"
            onClick={() => {
              toast.show("Come here.", { stays: true });
            }}
          >
            Call
          </Button>
          <Button
            variant="secondary"
            onClick={() => {
              toast.show("Saved.");
            }}
          >
            Save
          </Button>
        </main>
      );
    }
    const messages = () => visible().getAllByRole("listitem").map((item) => item.querySelector("p")?.textContent);

    it("outlasts the others, is announced once and takes no focus", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      render(
        <ToastProvider>
          <Both />
        </ToastProvider>,
      );
      const call = screen.getByRole("button", { name: "Call" });
      await user.click(call);
      const announced = screen.getByRole("status").firstElementChild;
      await user.click(screen.getByRole("button", { name: "Save" }));
      expect(messages()).toEqual(["Come here.", "Saved."]);
      act(() => {
        vi.advanceTimersByTime(toastDuration * 100);
      });
      expect(messages()).toEqual(["Come here."]);
      // The same node still: it is not read out again.
      expect(screen.getByRole("status").children).toHaveLength(1);
      expect(screen.getByRole("status").firstElementChild).toBe(announced);
      expect(screen.getByRole("button", { name: "Save" })).toHaveFocus();
      vi.useRealTimers();
      expect(await axe(document.body)).toHaveNoViolations();
    });

    it.each(["{Enter}", "{Escape}"])("goes with the keyboard: %s on its Close button", async (key) => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      render(
        <ToastProvider>
          <Both />
        </ToastProvider>,
      );
      await user.click(screen.getByRole("button", { name: "Call" }));
      await user.tab();
      await user.tab();
      expect(visible().getByRole("button", { name: "Close" })).toHaveFocus();
      await user.keyboard(key);
      expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
      expect(screen.getByRole("button", { name: "Save" })).toHaveFocus();
    });

    it("is not the one closed to make room while there is another", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      render(
        <ToastProvider>
          <Both />
        </ToastProvider>,
      );
      const [call, save] = [screen.getByRole("button", { name: "Call" }), screen.getByRole("button", { name: "Save" })];
      await user.click(call);
      for (let i = 0; i < 4; i += 1) await user.click(save);
      expect(messages()).toEqual(["Come here.", "Saved.", "Saved."]);
      // More that stay: the last ordinary one keeps a place of its own beside three of them.
      for (let i = 0; i < 2; i += 1) await user.click(call);
      expect(messages()).toEqual(["Come here.", "Saved.", "Come here.", "Come here."]);
    });

    it("three that stay leave one more place, where an ordinary one is seen", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      function Three() {
        const toast = useToast();
        return (
          <>
            <Button variant="secondary" onClick={() => toast.show("Come here.", { stays: true })}>
              Call
            </Button>
            <Button variant="secondary" onClick={() => toast.show("The walk-in was not logged.", { tone: "bad" })}>
              Fail
            </Button>
            <Button variant="secondary" onClick={() => toast.show("Saved.")}>
              Save
            </Button>
          </>
        );
      }
      render(
        <ToastProvider>
          <Three />
        </ToastProvider>,
      );
      const press = (name: string) => user.click(screen.getByRole("button", { name }));
      const ids = () => visible().getAllByRole("listitem").map((item) => item.getAttribute("data-toast-id"));
      const three = ["Come here.", "Come here.", "Come here."];
      for (let i = 0; i < 3; i += 1) await press("Call");
      const staying = ids();

      // Seen beside them, and gone after its own time; the three stay.
      await press("Fail");
      expect(messages()).toEqual([...three, "Problem: The walk-in was not logged."]);
      expect(screen.getByRole("status")).toHaveTextContent(/Problem: The walk-in was not logged\.$/);
      act(() => {
        vi.advanceTimersByTime(toastDuration + 100);
      });
      expect(messages()).toEqual(three);
      expect(ids()).toEqual(staying);

      // The place is for one: the next ordinary one takes it.
      await press("Fail");
      await press("Save");
      expect(messages()).toEqual([...three, "Saved."]);
      expect(ids().slice(0, 3)).toEqual(staying);

      // A fourth that stays closes the oldest that stays, not the ordinary one.
      await press("Call");
      expect(messages()).toEqual(["Come here.", "Come here.", "Saved.", "Come here."]);
      expect(ids().slice(0, 2)).toEqual(staying.slice(1));
    });

    it("keeps its place among several shown at once", async () => {
      const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
      function Burst() {
        const toast = useToast();
        return (
          <Button
            variant="primary"
            onClick={() => {
              toast.show("Come here.", { stays: true });
              for (let i = 1; i <= 4; i += 1) toast.show(`Saved ${String(i)}.`);
            }}
          >
            Burst
          </Button>
        );
      }
      render(
        <ToastProvider>
          <Burst />
        </ToastProvider>,
      );
      await user.click(screen.getByRole("button", { name: "Burst" }));
      expect(messages()).toEqual(["Come here.", "Saved 3.", "Saved 4."]);
    });
  });

  it("shows at most three toasts: a fourth closes the oldest", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    function Many() {
      const toast = useToast();
      const [n, setN] = useState(1);
      return (
        <Button
          variant="primary"
          onClick={() => {
            toast.show(`Saved ${String(n)}.`);
            setN(n + 1);
          }}
        >
          Save
        </Button>
      );
    }
    render(
      <ToastProvider>
        <Many />
      </ToastProvider>,
    );
    for (let i = 0; i < 4; i += 1) await user.click(screen.getByRole("button", { name: "Save" }));
    const items = visible().getAllByRole("listitem");
    expect(items.map((item) => item.querySelector("p")?.textContent)).toEqual(["Saved 2.", "Saved 3.", "Saved 4."]);
    // Five at once (no render between them) still shows three.
    function Burst() {
      const toast = useToast();
      return (
        <Button
          variant="secondary"
          onClick={() => {
            for (let i = 1; i <= 5; i += 1) toast.show(`Burst ${String(i)}.`);
          }}
        >
          Burst
        </Button>
      );
    }
    render(
      <ToastProvider>
        <Burst />
      </ToastProvider>,
    );
    await user.click(screen.getByRole("button", { name: "Burst" }));
    const regions = screen.getAllByRole("region", { name: "Notifications" });
    expect(within(regions[1] as HTMLElement).getAllByRole("listitem")).toHaveLength(3);
  });

  it("an oldest toast closed by a new one puts focus back as Close does", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    function Many() {
      const toast = useToast();
      return (
        <Button
          variant="primary"
          onClick={() => {
            toast.show("Saved.");
          }}
        >
          Save
        </Button>
      );
    }
    render(
      <ToastProvider>
        <Many />
      </ToastProvider>,
    );
    const save = screen.getByRole("button", { name: "Save" });
    for (let i = 0; i < 3; i += 1) await user.click(save);
    const first = visible().getAllByRole("button", { name: "Close" })[0] as HTMLElement;
    // Focus arrives in the oldest toast from Save, then a fourth toast is raised (as a push would).
    save.focus();
    await user.tab();
    expect(first).toHaveFocus();
    act(() => {
      save.click();
    });
    expect(visible().getAllByRole("listitem")).toHaveLength(3);
    expect(save).toHaveFocus();
  });

  it("keeps room at the bottom of the page only while toasts show", async () => {
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    render(
      <ToastProvider>
        <Saver />
      </ToastProvider>,
    );
    const root = document.documentElement;
    const before = root.className;
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(root.className).not.toBe(before);
    expect(root.className).toMatch(/roomForToasts/);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(toastDuration + 100);
    });
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    expect(root.className).toBe(before);
  });
});
