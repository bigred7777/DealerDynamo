import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { settingCatalog } from "../../features/settings/settingCatalog";
import { fakeOperatorId } from "../fakeAccount";
import { problemResponse } from "../handlers";
import type { Entitlement } from "./limits";

export type SettingView = components["schemas"]["SettingView"];
export type ApprovedSource = components["schemas"]["OpsThirdPartyConsentSourceView"];
export type LeadSourceView = components["schemas"]["OpsLeadSourceView"];

/** One stored setting row: the group's (`rooftopId` null) or a store's own. */
export interface SettingRowFixture {
  key: string;
  rooftopId: string | null;
  value: string;
  rowVersion: string;
}

let sequence = 0;
function nextVersion(): string {
  sequence += 1;
  return btoa(`s${String(sequence).padStart(7, "0")}`);
}

const quoted = (rowVersion: string) => `"${rowVersion}"`;

/** A stored setting value (a fresh row version). */
export function settingRow(key: string, value: string, rooftopId: string | null = null): SettingRowFixture {
  return { key, rooftopId, value, rowVersion: nextVersion() };
}

/** A made-up lead source of the dealer. */
export function leadSource(n: number, name: string, overrides: Partial<LeadSourceView> = {}): LeadSourceView {
  return { id: `00000000-0000-4000-8000-0000000a${String(n).padStart(4, "0")}`, name, category: "Internet", provider: null, ...overrides };
}

/** An approved source for lead source `source`, added by `approvedBy` (the signed-in operator by default). */
export function approvedSource(n: number, source: LeadSourceView, overrides: Partial<ApprovedSource> = {}): ApprovedSource {
  return {
    id: `00000000-0000-4000-8000-0000000f${String(n).padStart(4, "0")}`,
    leadSourceId: source.id,
    leadSourceName: source.name,
    approvedAt: "2026-11-15T12:00:00Z",
    approvedBy: fakeOperatorId,
    reason: "Contract C-EXAMPLE-1, indemnity on file",
    rowVersion: nextVersion(),
    ...overrides,
  };
}

export interface FakeSettingsOptions {
  rows?: SettingRowFixture[];
  /** Channel switch keys whose channel is not in the contract (`sms.enabled`, `email.enabled`): they read off, source entitlement-clamped. */
  clamped?: string[];
  /** Views of keys this console does not know, added at the end of every list. */
  extraViews?: SettingView[];
  /** A key whose tier the fake reports as System (to test a read-only system setting). */
  systemKeys?: string[];
  leadSources?: LeadSourceView[];
  /** Answer the lead source list as cut short at this many items (the server's cap), with the true total. */
  leadSourceCap?: number;
  approved?: ApprovedSource[];
  /** The contract limits as `GET /ops/tenants/{id}/entitlements` answers (whether the consent override is on). */
  entitlements?: Entitlement[];
  /** Answer `GET .../settings` with this instead (for failures). */
  listResponse?: () => Response;
}

export interface SettingWrite {
  method: "PUT" | "DELETE";
  key: string;
  rooftopId: string | null;
  ifMatch: string | null;
  value?: string | null | undefined;
  reason: string | null | undefined;
}

export interface LeadSourceWrite {
  method: "POST" | "DELETE";
  leadSourceId: string | null | undefined;
  ifMatch: string | null;
  reason: string | null | undefined;
}

export interface FakeSettings {
  handlers: HttpHandler[];
  writes: SettingWrite[];
  leadSourceWrites: LeadSourceWrite[];
  /** The levels the list was read at ("group" or a store id), in order. */
  listRequests: string[];
  rows: () => SettingRowFixture[];
  approved: () => ApprovedSource[];
  /** Someone else sets a value behind the page's back (a new row version; created when missing). */
  touch: (key: string, rooftopId: string | null, value: string) => void;
  /** Someone else removes a stored value behind the page's back. */
  remove: (key: string, rooftopId: string | null) => void;
  /** Someone else removes an approved source behind the page's back. */
  removeApproved: (leadSourceId: string) => void;
  /** Someone else removes an approved source and approves it again behind the page's back (a new row with a new version). */
  reapprove: (leadSourceId: string) => void;
  /** Answer the next settings writes with this instead of the fake's rules. */
  answerWritesWith: (respond: (() => Response | Promise<Response>) | undefined) => void;
  /** Answer the next lead source writes with this instead of the fake's rules. */
  answerLeadSourceWritesWith: (respond: (() => Response | Promise<Response>) | undefined) => void;
}

const invalid = (field: string, message: string) =>
  problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors: { [field]: [message] } });

/**
 * A fake of one dealer's settings and approved lead sources with the server's rules (OpsSettingsEndpoints, SettingsService,
 * OpsThirdPartyConsentEndpoints, OpsLeadSourceEndpoints):
 * - `GET .../settings?rooftopId=`: every catalog key in catalog order, the value at the level (store row for Rooftop/Both keys at a
 *   store, then the group row for Tenant/Both keys, then the default), the source, `editable` for the operator tier and the level, and
 *   the row version of the row at that level (the group row for a Tenant key).
 * - `PUT .../settings/{key}` (`{rooftopId?, value, reason}`): reason required; level must fit the scope; numbers within the catalog's
 *   range; If-Match: none needed to create, 412 when sent for a missing row, 428 when missing for an existing row, 412 when stale; 204 with
 *   the new ETag.
 * - `DELETE .../settings/{key}?rooftopId=&reason=`: a store's own value only; reason required; If-Match required (428 / 412); 404 when the
 *   store has no row; 204.
 * - Lead sources (`GET .../lead-sources`), approved sources (GET, POST `{leadSourceId, reason}`: 400 / 409; DELETE `?reason=` with
 *   If-Match: 428 / 412 / 404), and the entitlements as given.
 */
export function fakeSettings(tenantId: string, options: FakeSettingsOptions = {}): FakeSettings {
  let rows = [...(options.rows ?? [])];
  let approved = [...(options.approved ?? [])];
  const sources = options.leadSources ?? [];
  const writes: SettingWrite[] = [];
  const leadSourceWrites: LeadSourceWrite[] = [];
  const listRequests: string[] = [];
  let override: (() => Response | Promise<Response>) | undefined;
  let leadOverride: (() => Response | Promise<Response>) | undefined;
  const same = (id: unknown) => String(id).toLowerCase() === tenantId.toLowerCase();
  const find = (key: string, rooftopId: string | null) => rows.find((r) => r.key === key && r.rooftopId === rooftopId);

  const views = (rooftopId: string | null): SettingView[] => [
    ...settingCatalog.map((d) => {
      const own = d.scope !== "Tenant" && rooftopId !== null ? find(d.key, rooftopId) : undefined;
      const group = d.scope !== "Rooftop" ? find(d.key, null) : undefined;
      let value: string | null = own?.value ?? group?.value ?? d.defaultValue;
      let source = own !== undefined ? "rooftop" : group !== undefined ? "tenant" : "default";
      if ((options.clamped ?? []).includes(d.key) && value !== "false") {
        value = "false";
        source = "entitlement-clamped";
      }
      const tier = (options.systemKeys ?? []).includes(d.key) ? "System" : d.tier;
      const fits = rooftopId === null ? d.scope !== "Rooftop" : d.scope !== "Tenant";
      const level = d.scope === "Tenant" ? null : rooftopId;
      return {
        key: d.key,
        value,
        source,
        editable: tier !== "System" && fits,
        type: d.serverType,
        scope: d.scope,
        editableBy: tier,
        enumValues: d.control.type === "choice" ? d.control.options.map((o) => o.value) : null,
        rowVersion: find(d.key, level)?.rowVersion ?? null,
      };
    }),
    ...(options.extraViews ?? []),
  ];

  const handlers: HttpHandler[] = [
    http.get("/ops/tenants/:tenantId/settings", ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const rooftopId = new URL(request.url).searchParams.get("rooftopId");
      listRequests.push(rooftopId ?? "group");
      if (options.listResponse !== undefined) return options.listResponse();
      return HttpResponse.json(views(rooftopId));
    }),
    http.put("/ops/tenants/:tenantId/settings/:key", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const key = String(params["key"]);
      const body = (await request.json()) as { rooftopId?: string | null; value?: string | null; reason?: string | null };
      const ifMatch = request.headers.get("If-Match");
      const rooftopId = body.rooftopId ?? null;
      writes.push({ method: "PUT", key, rooftopId, ifMatch, value: body.value, reason: body.reason });
      if (override !== undefined) return await override();
      const definition = settingCatalog.find((d) => d.key === key);
      if (definition === undefined) return invalid("key", "Unknown setting.");
      if (body.value === undefined || body.value === null) return invalid("value", "Required.");
      if ((body.reason ?? "").trim() === "") return invalid("reason", "Required for an operator change.");
      if ((rooftopId === null && definition.scope === "Rooftop") || (rooftopId !== null && definition.scope === "Tenant")) {
        return invalid("rooftopId", "This setting is not set at this level: send a rooftopId for a rooftop setting, none for a tenant setting.");
      }
      const value = body.value.trim();
      if (value === "") return invalid("value", "A value is required.");
      const control = definition.control;
      if (control.type === "number") {
        const n = Number(value);
        if (!Number.isInteger(n)) return invalid("value", "Must be a whole number.");
        if (n < control.min || n > control.max) return invalid("value", `Must be between ${String(control.min)} and ${String(control.max)}.`);
      }
      const target = find(key, rooftopId);
      if (target === undefined && ifMatch !== null) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      if (target !== undefined && ifMatch === null) return problemResponse(428, "precondition-required", "This update needs an If-Match header.");
      if (target !== undefined && ifMatch !== quoted(target.rowVersion)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      const saved = { key, rooftopId, value, rowVersion: nextVersion() };
      rows = target === undefined ? [...rows, saved] : rows.map((r) => (r === target ? saved : r));
      return new HttpResponse(null, { status: 204, headers: { ETag: quoted(saved.rowVersion) } });
    }),
    http.delete("/ops/tenants/:tenantId/settings/:key", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const key = String(params["key"]);
      const query = new URL(request.url).searchParams;
      const rooftopId = query.get("rooftopId");
      const reason = query.get("reason");
      const ifMatch = request.headers.get("If-Match");
      writes.push({ method: "DELETE", key, rooftopId, ifMatch, reason });
      if (override !== undefined) return await override();
      const definition = settingCatalog.find((d) => d.key === key);
      if (definition === undefined) return invalid("key", "Unknown setting.");
      if (rooftopId === null) return invalid("rooftopId", "Required: only a store's own value can be cleared.");
      if ((reason ?? "").trim() === "") return invalid("reason", "Required for an operator change.");
      if (ifMatch === null) return problemResponse(428, "precondition-required", "This update needs an If-Match header.");
      if (definition.scope === "Tenant") return invalid("rooftopId", "This setting is set for the whole group only.");
      const target = find(key, rooftopId);
      if (target === undefined) return problemResponse(404, "not-found", "The store has no value of its own for this setting.");
      if (ifMatch !== quoted(target.rowVersion)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      rows = rows.filter((r) => r !== target);
      return new HttpResponse(null, { status: 204 });
    }),
    http.get("/ops/tenants/:tenantId/lead-sources", ({ params }) =>
      same(params["tenantId"])
        ? HttpResponse.json({
            items: options.leadSourceCap === undefined ? sources : sources.slice(0, options.leadSourceCap),
            total: sources.length,
            truncated: options.leadSourceCap !== undefined && sources.length > options.leadSourceCap,
          })
        : undefined,
    ),
    http.get("/ops/tenants/:tenantId/third-party-consent-sources", ({ params }) => (same(params["tenantId"]) ? HttpResponse.json(approved) : undefined)),
    http.post("/ops/tenants/:tenantId/third-party-consent-sources", async ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const body = (await request.json()) as { leadSourceId?: string | null; reason?: string | null };
      leadSourceWrites.push({ method: "POST", leadSourceId: body.leadSourceId, ifMatch: null, reason: body.reason });
      if (leadOverride !== undefined) return await leadOverride();
      if (body.leadSourceId === undefined || body.leadSourceId === null) return invalid("leadSourceId", "Required.");
      const reason = (body.reason ?? "").trim();
      if (reason === "") return invalid("reason", "Required: the contract reference and indemnity acknowledgement.");
      const source = sources.find((s) => s.id === body.leadSourceId);
      if (source === undefined) return invalid("leadSourceId", "The tenant has no such lead source.");
      if (approved.some((a) => a.leadSourceId === source.id)) return problemResponse(409, "conflict", "The lead source is already on the allowlist.");
      const row = approvedSource(90 + approved.length, source, { reason, approvedAt: "2026-12-10T15:00:00Z" });
      approved = [...approved, row];
      return HttpResponse.json(row, { status: 201, headers: { ETag: quoted(row.rowVersion) } });
    }),
    http.delete("/ops/tenants/:tenantId/third-party-consent-sources/:leadSourceId", ({ params, request }) => {
      if (!same(params["tenantId"])) return undefined;
      const leadSourceId = String(params["leadSourceId"]);
      const reason = new URL(request.url).searchParams.get("reason");
      const ifMatch = request.headers.get("If-Match");
      leadSourceWrites.push({ method: "DELETE", leadSourceId, ifMatch, reason });
      if (leadOverride !== undefined) return leadOverride();
      if ((reason ?? "").trim() === "") return invalid("reason", "Required: why the source is removed.");
      if (ifMatch === null) return problemResponse(428, "precondition-required", "Missing If-Match.");
      const row = approved.find((a) => a.leadSourceId === leadSourceId);
      if (row === undefined) return problemResponse(404, "not-found", `Lead source ${leadSourceId} is not on the allowlist.`);
      if (ifMatch !== quoted(row.rowVersion)) return problemResponse(412, "precondition-failed", "The resource was changed by someone else.");
      approved = approved.filter((a) => a !== row);
      return new HttpResponse(null, { status: 204 });
    }),
    http.get("/ops/tenants/:tenantId/entitlements", ({ params }) => (same(params["tenantId"]) ? HttpResponse.json(options.entitlements ?? []) : undefined)),
  ];

  return {
    handlers,
    writes,
    leadSourceWrites,
    listRequests,
    rows: () => rows,
    approved: () => approved,
    touch: (key, rooftopId, value) => {
      const saved = { key, rooftopId, value, rowVersion: nextVersion() };
      const target = find(key, rooftopId);
      rows = target === undefined ? [...rows, saved] : rows.map((r) => (r === target ? saved : r));
    },
    remove: (key, rooftopId) => {
      rows = rows.filter((r) => !(r.key === key && r.rooftopId === rooftopId));
    },
    removeApproved: (leadSourceId) => {
      approved = approved.filter((a) => a.leadSourceId !== leadSourceId);
    },
    reapprove: (leadSourceId) => {
      approved = approved.map((a) =>
        a.leadSourceId === leadSourceId ? { ...a, approvedAt: "2026-12-10T15:00:00Z", rowVersion: nextVersion() } : a,
      );
    },
    answerWritesWith: (respond) => {
      override = respond;
    },
    answerLeadSourceWritesWith: (respond) => {
      leadOverride = respond;
    },
  };
}
