import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it } from "vitest";
import { queryClient } from "../api/queryClient";
import { fakeAccountServer } from "../test/fakeAccount";
import { fakeRealtime } from "../test/fakeRealtime";
import { crmId, exampleStore, fakeCrmServer, salespersonCodes } from "../test/fixtures/crm";
import { server } from "../test/server";
import { appSettled } from "../test/settled";
import { App } from "./App";

describe("App", () => {
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    queryClient.clear();
  });

  it("sends a signed-out visitor from the start page to sign-in", async () => {
    server.use(...fakeAccountServer({ kind: "staff" }).handlers);
    window.history.replaceState(null, "", "/");
    render(<App />);
    expect(await screen.findByRole("heading", { level: 1, name: "Sign in" })).toBeInTheDocument();
    await waitFor(() => {
      expect(window.location.pathname).toBe("/sign-in");
    });
  });

  it("a toast with a link renders and navigates when rendered through App", async () => {
    // Through App itself (its own router and toast provider), not the test render: the toast's link needs the router above it.
    const store = { ...exampleStore, permissions: salespersonCodes };
    server.use(
      ...fakeAccountServer({ kind: "dealerUser", session: "full", stores: [store] }).handlers,
      ...fakeCrmServer({ stores: [store] }).handlers,
    );
    window.history.replaceState(null, "", "/crm");
    const user = userEvent.setup();
    render(<App />);
    expect(await screen.findByRole("heading", { level: 1, name: "My day" })).toBeInTheDocument();
    await waitFor(() => {
      expect(fakeRealtime().openUrls()).toEqual(["/hubs/notifications"]);
    });
    const leadId = crmId("f1", 1);
    act(() => {
      fakeRealtime().emitCrm("assigned", "crm.lead.assigned", { leadId, customerId: crmId("f2", 1), rooftopId: store.rooftopId, assignedUserId: crmId("b0", 1) });
    });
    const toasts = within(await screen.findByRole("region", { name: "Notifications" }));
    await user.click(toasts.getByRole("link", { name: "Open the lead" }));
    await waitFor(() => {
      expect(window.location.pathname).toBe(`/crm/leads/${leadId}`);
    });
    expect(screen.queryByRole("region", { name: "Notifications" })).not.toBeInTheDocument();
    await appSettled();
  });
});
