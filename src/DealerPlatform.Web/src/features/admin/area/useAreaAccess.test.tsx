import { screen, waitFor } from "@testing-library/react";
import { http } from "msw";
import { describe, expect, it } from "vitest";
import { DealerTestArea, ViewAsTestArea } from "../../../test/adminArea";
import { fakeAdminServer, fakeSessionId, liveSession } from "../../../test/fixtures/admin";
import { problemResponse } from "../../../test/handlers";
import { renderWithProviders } from "../../../test/render";
import { server } from "../../../test/server";
import { useAdminQuery } from "./useAdminQuery";
import { useAreaAccess } from "./useAreaAccess";

const tenantId = "00000000-0000-4000-8000-0000000000a1";

const stateOf = (query: { isError: boolean; isSuccess: boolean }) => (query.isError ? "refused" : query.isSuccess ? "read" : "reading");

/** Reads the settings list and the connections, and shows what the area's access is. */
function Probe() {
  const settings = useAdminQuery("/api/settings", {});
  const connections = useAdminQuery("/api/admin/connections", {});
  const access = useAreaAccess();
  return (
    <>
      <p>{`Access: ${access}`}</p>
      <p>{`Settings: ${stateOf(settings)}`}</p>
      <p>{`Connections: ${stateOf(connections)}`}</p>
    </>
  );
}

const refuse = (path: string, slug: string) => http.get(path, () => problemResponse(403, slug, "Access denied."));

describe("useAreaAccess", () => {
  it("A_settings_refusal_is_left_to_the_settings_page", async () => {
    server.use(...fakeAdminServer({ tenantId }).handlers);
    server.use(refuse("/api/settings", "forbidden"));
    renderWithProviders(
      <DealerTestArea tenantId={tenantId}>
        <Probe />
      </DealerTestArea>,
    );
    expect(await screen.findByText("Settings: refused")).toBeInTheDocument();
    expect(await screen.findByText("Connections: read")).toBeInTheDocument();
    expect(screen.getByText("Access: ok")).toBeInTheDocument();
  });

  it("An_admin_read_refusal_means_the_right_was_removed", async () => {
    server.use(...fakeAdminServer({ tenantId }).handlers);
    server.use(refuse("/api/admin/connections", "forbidden"));
    renderWithProviders(
      <DealerTestArea tenantId={tenantId}>
        <Probe />
      </DealerTestArea>,
    );
    expect(await screen.findByText("Access: adminRemoved")).toBeInTheDocument();
  });

  it("A_refused_account_on_any_read_is_reported", async () => {
    server.use(...fakeAdminServer({ tenantId }).handlers);
    server.use(refuse("/api/settings", "tenant-access-denied"));
    renderWithProviders(
      <DealerTestArea tenantId={tenantId}>
        <Probe />
      </DealerTestArea>,
    );
    expect(await screen.findByText("Access: accountRefused")).toBeInTheDocument();
  });

  it("is always ok while staff view as the dealer", async () => {
    server.use(
      ...fakeAdminServer({ tenantId, caller: "operator", sessions: [liveSession(1)] }).handlers,
    );
    // Later handlers answer first.
    server.use(refuse("/api/admin/connections", "forbidden"));
    renderWithProviders(
      <ViewAsTestArea tenantId={tenantId} sessionId={fakeSessionId(1)}>
        <Probe />
      </ViewAsTestArea>,
    );
    expect(await screen.findByText("Connections: refused")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByText("Access: ok")).toBeInTheDocument();
    });
  });
});
