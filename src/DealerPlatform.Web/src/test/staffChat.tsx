import type { ReactElement, ReactNode } from "react";
import { StaffChatClockContext } from "../features/chat/staff/staffClock";
import { fakeAccountServer, fakeOperatorId } from "./fakeAccount";
import { fakeChatServer, type FakeChatOptions, type FakeChatServer, type FakeTenantStatus } from "./fixtures/chat";
import { anyDealerOnboarding } from "./fixtures/onboarding";
import { fakeDealer, fakeServerNow, tenantDetail, type FakeDealer } from "./fixtures/tenants";
import { problemResponse } from "./handlers";
import { renderApp, type RenderAppOptions, type RenderAppResult } from "./renderApp";
import { server } from "./server";
import { http } from "msw";

/** The signed-in staff member's sign-in subject (the fake account's operator id) and two other staff members. */
export const staffMe = fakeOperatorId;
export const otherStaff = "22222222-2222-4222-8222-222222222222";
export const removedStaff = "33333333-3333-4333-8333-333333333333";
export const otherStaffAddress = "support1@example.com";

/** A dealer as both fakes know it (the chat server's inbox and `GET /ops/tenants/{id}`). */
export interface StaffChatDealer {
  tenantId: string;
  name: string;
  status?: FakeTenantStatus;
  trialEndsAt?: string | null;
}

export interface StaffChatRig {
  chat: FakeChatServer;
  dealers: Map<string, FakeDealer>;
  /** Changes a dealer's status on both fakes (someone else closed, suspended or reopened it). */
  setStatus: (tenantId: string, status: FakeTenantStatus) => void;
}

/**
 * A signed-in staff member, the fake chat server for them (other staff: `otherStaff` with an address, `removedStaff` without one), each
 * dealer's `GET /ops/tenants/{id}` (an unknown id answers 404) and the texting tab's reads, all in use.
 */
export function staffChat(dealers: StaffChatDealer[], chat: Partial<FakeChatOptions> = {}): StaffChatRig {
  const account = fakeAccountServer({ kind: "staff", session: "full" });
  const fake = fakeChatServer({
    caller: { kind: "staff", subject: staffMe },
    tenants: dealers.map((d) => ({ tenantId: d.tenantId, name: d.name, status: d.status ?? "Active" })),
    staffAddresses: { [otherStaff]: otherStaffAddress },
    ...chat,
  });
  const details = new Map(
    dealers.map((d) => [
      d.tenantId.toLowerCase(),
      fakeDealer(tenantDetail({ id: d.tenantId, name: d.name, status: d.status ?? "Active", trialEndsAt: d.trialEndsAt ?? null })),
    ]),
  );
  server.use(http.get("/ops/tenants/:tenantId", () => problemResponse(404, "not-found", "The tenant or record was not found.")));
  server.use(...account.handlers, ...anyDealerOnboarding(), ...[...details.values()].flatMap((d) => d.handlers), ...fake.handlers);
  return {
    chat: fake,
    dealers: details,
    setStatus: (tenantId, status) => {
      fake.setTenantStatus(tenantId, status);
      const detail = details.get(tenantId.toLowerCase());
      if (detail !== undefined) detail.setTenant({ ...detail.current(), status, trialEndsAt: null });
    },
  };
}

/** Renders the app at `route` with dealer chat's clock fixed at `now` (default the fake server's). */
export function renderStaffChat(
  route: string,
  { now = fakeServerNow, extra, ...options }: RenderAppOptions & { now?: Date; extra?: ReactNode } = {},
): RenderAppResult {
  const wrap = (app: ReactElement) => <StaffChatClockContext value={() => now}>{app}</StaffChatClockContext>;
  return renderApp(route, extra, { ...options, wrap });
}
