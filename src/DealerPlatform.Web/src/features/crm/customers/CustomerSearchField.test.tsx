import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { fakeCrmServer } from "../../../test/fixtures/crm";
import { customer360, emailPoint, phonePoint } from "../../../test/fixtures/crmCustomers";
import { storageText } from "../../../test/crmTasks";
import { renderWithProviders } from "../../../test/render";
import { server } from "../../../test/server";
import { appSettled } from "../../../test/settled";
import { CustomerSearchField } from "./CustomerSearchField";

/**
 * Choosing a customer inside a dialog (Task 15): the server's own search (an exact email, an exact phone number, or the first letters
 * of a last name or company name), sent on Search only, results as buttons. The text lives in the field's state and the in-memory
 * query only: never the address, storage, history or the console.
 */
const customers = [
  customer360(1, { emails: [emailPoint(1)], phones: [phonePoint(1)] }),
  customer360(8),
  customer360(3),
];

function open(crm: Parameters<typeof fakeCrmServer>[0] = {}) {
  const fake = fakeCrmServer({ customers, ...crm });
  server.use(...fake.handlers);
  const onPick = vi.fn();
  // In a main landmark, as on a page (the dialog's content is its own region there).
  const view = renderWithProviders(
    <main>
      <CustomerSearchField onPick={onPick} />
    </main>,
  );
  return { fake, onPick, view };
}

const box = () => screen.getByRole("searchbox", { name: "Find the customer" });
const searches = (fake: ReturnType<typeof fakeCrmServer>) => fake.customerRequests.filter((r) => r.method === "GET" && r.path === "/api/customers");

async function noAxeViolations() {
  await appSettled();
  expect(await axe(document.body)).toHaveNoViolations();
}

describe("CustomerSearchField", () => {
  it("Searches_on_Search_only_and_lists_the_matches_as_buttons_that_pick_by_id", async () => {
    const user = userEvent.setup();
    const { fake, onPick } = open();
    expect(box()).toHaveAccessibleDescription(
      "Search by a full email address, a full phone number, or the first letters of a last name or company name (at least 2).",
    );
    await user.type(box(), "Sam");
    await appSettled();
    expect(searches(fake)).toHaveLength(0);
    await user.click(screen.getByRole("button", { name: "Search" }));
    const found = await screen.findByRole("list", { name: "Customers found" });
    expect(searches(fake).at(-1)?.query).toMatchObject({ q: "Sam" });
    const buttons = within(found).getAllByRole("button");
    expect(buttons.map((b) => b.textContent)).toEqual([
      expect.stringContaining("Drew Sample"),
      expect.stringContaining("Jordan Sample"),
    ]);
    expect(buttons[1]).toHaveTextContent("customer1@example.com");
    expect(screen.getByTestId("customer-search-status")).toHaveTextContent("2 customers match.");
    await noAxeViolations();
    await user.click(buttons[1] as HTMLElement);
    expect(onPick).toHaveBeenCalledWith({ id: customer360(1).id, name: "Jordan Sample" });
  });

  it("Too_short_says_so_and_asks_nothing", async () => {
    const user = userEvent.setup();
    const { fake } = open();
    await user.type(box(), "S");
    await user.click(screen.getByRole("button", { name: "Search" }));
    expect(box()).toHaveAccessibleDescription(/Type at least 2 letters, a full email address or a full phone number\./);
    expect(box()).toHaveFocus();
    expect(searches(fake)).toHaveLength(0);
    await noAxeViolations();
  });

  it("No_match_says_so", async () => {
    const user = userEvent.setup();
    open();
    await user.type(box(), "Nobodyhere");
    await user.click(screen.getByRole("button", { name: "Search" }));
    await waitFor(() => {
      expect(screen.getByTestId("customer-search-status")).toHaveTextContent(
        "No customers match. Check the spelling, or search by a full email address or phone number.",
      );
    });
    expect(screen.queryByRole("list", { name: "Customers found" })).not.toBeInTheDocument();
    await noAxeViolations();
  });

  it("Failed_says_so_and_Try_again_searches_again", async () => {
    const user = userEvent.setup();
    const { fake } = open();
    fake.state.customers.failing = { "GET /api/customers": { status: 403, slug: "forbidden", title: "Access denied.", times: 1 } };
    await user.type(box(), "Sample");
    await user.click(screen.getByRole("button", { name: "Search" }));
    expect(await screen.findByRole("heading", { name: "Customers could not be loaded" })).toBeInTheDocument();
    await noAxeViolations();
    await user.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("list", { name: "Customers found" })).toBeInTheDocument();
  });

  it("More_matches_than_shown_says_to_search_more_exactly", async () => {
    const user = userEvent.setup();
    open({ customers: Array.from({ length: 30 }, (_, i) => customer360(i + 1, { lastName: "Sample" })) });
    await user.type(box(), "Sample");
    await user.click(screen.getByRole("button", { name: "Search" }));
    const found = await screen.findByRole("list", { name: "Customers found" });
    expect(within(found).getAllByRole("button")).toHaveLength(10);
    expect(screen.getByText("Showing the first 10 of 30. Search more exactly to see fewer.")).toBeInTheDocument();
  });

  it("The_search_text_never_reaches_the_address_storage_history_or_console", async () => {
    const user = userEvent.setup();
    const calls = (["log", "info", "warn", "error", "debug"] as const).map((name) => vi.spyOn(console, name));
    open();
    await user.type(box(), "customer1@example.com");
    await user.click(screen.getByRole("button", { name: "Search" }));
    await screen.findByRole("list", { name: "Customers found" });
    const said = [
      window.location.href,
      JSON.stringify(window.history.state),
      storageText(sessionStorage),
      storageText(localStorage),
      ...calls.flatMap((spy) => spy.mock.calls.map((args) => JSON.stringify(args))),
    ];
    expect(said.filter((text) => text.includes("customer1"))).toEqual([]);
  });
});
