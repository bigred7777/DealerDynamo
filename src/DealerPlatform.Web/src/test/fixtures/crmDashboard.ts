import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { problemResponse } from "../handlers";

/**
 * The store dashboard for the CRM fake (Task 16), typed from the generated schema and answering as `DashboardEndpoints` does: 403 when
 * the caller holds `report.read` at no store, 400 per field for a bad store id or day, a `to` before `from` or more than 366 days
 * (both days counted), 404 for a store outside the caller's `report.read` stores, else the store's figures. Made-up people only.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
export type CrmDashboard = Schemas["CrmDashboard"];

const id = (group: string, n: number) => `00000000-0000-4000-8${group.padStart(3, "0")}-${n.toString(16).padStart(12, "0")}`;

/** A busy month at a store: every figure, four sources and five people (one unreadable name, one not in the directory). */
export function dashboard(overrides: Partial<CrmDashboard> = {}): CrmDashboard {
  return {
    leads: 38,
    duplicates: 3,
    firstResponse: { medianMinutes: 12.5, averageMinutes: 41.2, withinSlaPercent: 86.7, noResponse: 8 },
    appointments: { set: 28, shown: 18, showRatePercent: 64.3 },
    sold: 9,
    lost: 4,
    closeRatePercent: 23.7,
    bySource: [
      { leadSourceId: id("5c", 1), name: "Example Cars Online", leads: 17, sold: 4 },
      { leadSourceId: id("5c", 2), name: "Walk-in", leads: 9, sold: 3 },
      { leadSourceId: id("5c", 3), name: "Dealer website", leads: 8, sold: 2 },
      { leadSourceId: id("5c", 4), name: "Phone", leads: 4, sold: 0 },
    ],
    bySalesperson: [
      { userId: id("b0", 2), displayName: "Morgan Example", leads: 14, calls: 31, emails: 22, texts: 18, appointmentsSet: 9, sold: 4 },
      { userId: id("b0", 3), displayName: "Riley Example", leads: 12, calls: 25, emails: 17, texts: 20, appointmentsSet: 8, sold: 3 },
      { userId: id("b0", 4), displayName: "Avery Fictional", leads: 7, calls: 12, emails: 9, texts: 6, appointmentsSet: 6, sold: 2 },
      { userId: id("b0", 5), displayName: "Name unavailable", leads: 0, calls: 3, emails: 0, texts: 1, appointmentsSet: 0, sold: 0 },
      { userId: id("b0", 6), displayName: "", leads: 0, calls: 0, emails: 0, texts: 0, appointmentsSet: 1, sold: 0 },
    ],
    ...overrides,
  };
}

/** Nothing in the days: the server sends 0 for every rate with nothing to divide. */
export function emptyDashboard(overrides: Partial<CrmDashboard> = {}): CrmDashboard {
  return {
    leads: 0,
    duplicates: 0,
    firstResponse: { medianMinutes: null, averageMinutes: null, withinSlaPercent: 0, noResponse: 0 },
    appointments: { set: 0, shown: 0, showRatePercent: 0 },
    sold: 0,
    lost: 0,
    closeRatePercent: 0,
    bySource: [],
    bySalesperson: [],
    ...overrides,
  };
}

export interface DashboardFailure {
  status: number;
  slug: string;
  title: string;
  /** How many reads it answers (this query is not retried on a 500 or 503). */
  times: number;
}

export interface DashboardState {
  /** Figures by store id (lower-case). A store with `report.read` and no entry answers `emptyDashboard()`. */
  figures: Record<string, CrmDashboard>;
  failing?: DashboardFailure | undefined;
}

export interface DashboardRequest {
  method: string;
  path: string;
  query: Record<string, string>;
}

const day = /^(\d{4})-(\d{2})-(\d{2})$/;
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The day number of "yyyy-MM-dd", or undefined when it is not a calendar day. */
function dayNumber(value: string | null): number | undefined {
  const match = day.exec(value ?? "");
  if (match === null) return undefined;
  const [y, m, d] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const at = Date.UTC(y, m - 1, d);
  const check = new Date(at);
  if (check.getUTCFullYear() !== y || check.getUTCMonth() !== m - 1 || check.getUTCDate() !== d) return undefined;
  return at / 86_400_000;
}

export function dashboardHandlers(
  state: DashboardState,
  requests: DashboardRequest[],
  options: { stores: () => MeRooftop[]; hold: (request: Request) => Promise<void> },
): HttpHandler[] {
  const holdsReports = (store: MeRooftop) => store.permissions.includes("report.read");
  return [
    http.get("/api/crm/dashboard", async ({ request }) => {
      const url = new URL(request.url);
      requests.push({ method: "GET", path: url.pathname, query: Object.fromEntries(url.searchParams) });
      await options.hold(request);
      const failure = state.failing;
      if (failure !== undefined && failure.times > 0) {
        failure.times -= 1;
        return problemResponse(failure.status, failure.slug, failure.title);
      }
      if (!options.stores().some(holdsReports)) return problemResponse(403, "forbidden", "Access denied.");
      const storeId = url.searchParams.get("rooftopId") ?? "";
      const errors: Record<string, string[]> = {};
      if (!uuid.test(storeId)) errors["rooftopId"] = ["Required: a rooftop id."];
      const from = dayNumber(url.searchParams.get("from"));
      const to = dayNumber(url.searchParams.get("to"));
      if (from === undefined) errors["from"] = ["Required: a date (yyyy-MM-dd)."];
      if (to === undefined) errors["to"] = ["Required: a date (yyyy-MM-dd)."];
      if (from !== undefined && to !== undefined) {
        if (to < from) errors["to"] = ["Must not be before from."];
        else if (to - from + 1 > 366) errors["to"] = ["The range may cover at most 366 days."];
      }
      if (Object.keys(errors).length > 0) return problemResponse(400, "validation-failed", "One or more validation errors occurred.", { errors });
      const store = options.stores().find((s) => s.rooftopId.toLowerCase() === storeId.toLowerCase());
      if (store === undefined || !holdsReports(store)) return problemResponse(404, "not-found", "The rooftop was not found.");
      return HttpResponse.json(state.figures[storeId.toLowerCase()] ?? emptyDashboard());
    }),
  ];
}
