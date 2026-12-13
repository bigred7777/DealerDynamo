import type { HttpHandler } from "msw";
import { Route, Routes } from "react-router";
import { paths } from "../app/paths";
import { InvitePersonPage } from "../features/admin/people/InvitePersonPage";
import { PeoplePage } from "../features/admin/people/PeoplePage";
import { PersonPage } from "../features/admin/people/PersonPage";
import { DealerTestArea, ViewAsTestArea } from "./adminArea";
import { fakeMe } from "./fakeAccount";
import { fakeAdminServer, fakeSessionId, liveSession, type FakeAdminOptions, type FakeAdminServer } from "./fixtures/admin";
import { fakePeople, type PersonFixture } from "./fixtures/people";
import { LocationProbe } from "./LocationProbe";
import { renderWithProviders, type RenderWithProvidersResult } from "./render";
import { server } from "./server";

export const peopleTenantId = fakeMe.tenantId;
/** The pages' clock: 13 Dec 2026, noon UTC. */
export const peopleNow = () => new Date("2026-12-13T12:00:00Z");

export interface PeopleAreaOptions extends Omit<FakeAdminOptions, "tenantId" | "people"> {
  people?: PersonFixture[];
  mode?: "dealer" | "viewAs";
  /** Handlers put before the fake's. */
  before?: HttpHandler[];
}

export interface PeopleAreaResult extends RenderWithProvidersResult {
  fake: FakeAdminServer;
  /** The router's current location (path, query, hash) and its state. */
  location: () => string;
  locationState: () => unknown;
  /** Where each page of the area is in this mode. */
  base: ReturnType<typeof paths.viewAs>;
}

/**
 * For tests of the People pages: the list, the invite page and the person page as the area mounts them (under `/admin` or
 * `/view-as/:tenantId`), in a <main> as the shell renders them, with the fake admin server and a probe of the router's location.
 */
export function renderPeopleArea(
  route: (base: ReturnType<typeof paths.viewAs>) => string | { pathname: string; state: unknown },
  options: PeopleAreaOptions = {},
): PeopleAreaResult {
  const { people, mode = "dealer", before = [], ...rest } = options;
  const fake = fakeAdminServer({
    tenantId: peopleTenantId,
    caller: mode === "dealer" ? "dealerAdmin" : "operator",
    ...(people === undefined ? {} : { people: fakePeople({ people }) }),
    ...(mode === "viewAs" ? { sessions: [liveSession(1)] } : {}),
    ...rest,
  });
  server.use(...before, ...fake.handlers);
  const base = mode === "dealer" ? paths.admin : paths.viewAs(peopleTenantId);
  let current = "";
  let state: unknown = null;
  const pages = (
    <Routes>
      <Route path={base.people} element={<PeoplePage now={peopleNow} />} />
      <Route path={base.invitePerson} element={<InvitePersonPage />} />
      <Route path={`${base.people}/:userId`} element={<PersonPage now={peopleNow} />} />
    </Routes>
  );
  const area =
    mode === "dealer" ? (
      <DealerTestArea tenantId={peopleTenantId}>{pages}</DealerTestArea>
    ) : (
      <ViewAsTestArea tenantId={peopleTenantId} sessionId={fakeSessionId(1)}>
        {pages}
      </ViewAsTestArea>
    );
  const result = renderWithProviders(
    <>
      <main>{area}</main>
      <LocationProbe
        onLocation={(location, locationState) => {
          current = location;
          state = locationState;
        }}
      />
    </>,
    { route: route(base) },
  );
  return { ...result, fake, base, location: () => current, locationState: () => state };
}
