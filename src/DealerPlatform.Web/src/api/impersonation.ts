import type { paths } from "./schema";

/** The header naming the dealer a staff member views as (`TenantResolutionMiddleware.ImpersonationHeader`). */
export const impersonateTenantHeader = "X-Impersonate-Tenant";
/** The header naming the staff member's impersonation session (`ImpersonationSessions.SessionHeader`). */
export const impersonationSessionHeader = "X-Impersonation-Session";

/**
 * The only requests that may carry the two impersonation headers: exactly the operations whose OpenAPI entry documents them
 * (`config/impersonationHeaders.test.ts` pins this both ways). Never `/ops/*`, `/api/account/*`, `/api/me`, the key write
 * (`PUT /api/admin/connections/{connectionId}/secret`) or the clear (`DELETE /api/settings/{key}`).
 */
export const impersonationHeaderAllowList = [
  { method: "GET", path: "/api/admin/overview" },
  { method: "GET", path: "/api/admin/onboarding" },
  { method: "GET", path: "/api/admin/entitlements" },
  { method: "GET", path: "/api/admin/usage" },
  { method: "GET", path: "/api/admin/usage/stores" },
  { method: "GET", path: "/api/admin/lead-sources" },
  { method: "GET", path: "/api/admin/connections" },
  { method: "GET", path: "/api/admin/history" },
  // People (user management): the list and its options, read-only. None of the People writes (six, the two-factor reset
  // included) may carry the headers (U11).
  { method: "GET", path: "/api/admin/people" },
  { method: "GET", path: "/api/admin/people/options" },
  { method: "GET", path: "/api/settings" },
  { method: "PUT", path: "/api/settings/{key}" },
] as const satisfies readonly { method: "GET" | "PUT"; path: keyof paths }[];

export type ImpersonatedOperation = (typeof impersonationHeaderAllowList)[number];

/**
 * A request that would carry an impersonation header where it may not: outside the allow-list, only one of the two, or a value
 * that is empty or holds several values. Thrown before anything is sent. The message is fixed: it never names a value.
 */
export class ImpersonationHeaderError extends Error {
  override readonly name = "ImpersonationHeaderError";

  constructor() {
    super("This request cannot carry the impersonation headers.");
  }
}

/**
 * A path parameter as the client sends it: unreserved characters only (setting keys and ids). Anything percent-encoded (an
 * encoded slash or dot), and an empty segment, never matches.
 */
const segment = "[A-Za-z0-9._~-]+";

function compile(template: string): RegExp {
  const source = template
    .split("/")
    .map((part) => (/^\{[^}]+\}$/.test(part) ? segment : part.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")))
    .join("/");
  // Case-sensitive and anchored: an upper-case segment, a trailing slash or an extra segment is not on the list.
  return new RegExp(`^${source}$`);
}

const compiled = impersonationHeaderAllowList.map((entry) => ({ method: entry.method, pattern: compile(entry.path) }));

/** Whether `method` and the final, normalized `pathname` are one of the allow-list's operations. */
export function isImpersonationAllowed(method: string, pathname: string): boolean {
  return compiled.some((entry) => entry.method === method && entry.pattern.test(pathname));
}

/** Whether a header value is usable: present, not blank, and one value (a joined list holds a comma). */
function isSingleValue(value: string): boolean {
  return value.trim() !== "" && !value.includes(",");
}

/**
 * The client's check on the final request (`send` in `client.ts`): a request carrying neither header passes. One carrying either
 * must carry both, each with one non-blank value, go to this page's own origin, and be one of the allow-list's operations by its
 * final method and normalized path (never the template the caller named). Header names are matched ignoring case.
 */
export function checkImpersonationHeaders(request: Request, pageOrigin: string): void {
  const tenant = request.headers.get(impersonateTenantHeader);
  const session = request.headers.get(impersonationSessionHeader);
  if (tenant === null && session === null) {
    return;
  }
  if (tenant === null || session === null || !isSingleValue(tenant) || !isSingleValue(session)) {
    throw new ImpersonationHeaderError();
  }
  const url = new URL(request.url);
  if (url.origin !== pageOrigin || !isImpersonationAllowed(request.method, url.pathname)) {
    throw new ImpersonationHeaderError();
  }
}

/** Whether `name` is one of the two impersonation headers, in any casing. */
export function isImpersonationHeaderName(name: string): boolean {
  const lower = name.toLowerCase();
  return lower === impersonateTenantHeader.toLowerCase() || lower === impersonationSessionHeader.toLowerCase();
}

/** The two headers for a view of `tenantId` under `sessionId`, as `params.header` takes them. */
export function impersonationHeaders(tenantId: string, sessionId: string): { "X-Impersonate-Tenant": string; "X-Impersonation-Session": string } {
  return { [impersonateTenantHeader]: tenantId, [impersonationSessionHeader]: sessionId };
}
