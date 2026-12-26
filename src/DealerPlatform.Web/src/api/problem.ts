import { readEtag } from "./etag";

/** The base of the API's problem type URIs: https://dealer-platform/errors/{slug}. */
const problemTypeBase = "https://dealer-platform/errors/";

/** The full problem type URI for a slug, as the API writes it in `type`. */
export function problemType(slug: string): string {
  return problemTypeBase + slug;
}

/**
 * A refused API request: the status, the problem details the API sent (RFC 9457) and the response's `ETag`.
 * `message` is safe to show: it comes from the status or the problem's title, never from a request body or raw response text.
 */
export class ApiError extends Error {
  override readonly name = "ApiError";
  readonly status: number;
  /** The problem type URI, such as https://dealer-platform/errors/precondition-failed. */
  readonly type?: string;
  /**
   * The problem's `detail`, exactly as the server wrote it (for example "Unknown plan.", or a sentence naming body properties in
   * camelCase). Not for staff as it is: a screen may show it only through its own per-endpoint mapping from the sentences that
   * endpoint is known to send to plain wording, with a generic fallback (see `features/dealers/createDealerErrors.ts`). `message` is
   * the safe default.
   */
  readonly serverDetail?: string;
  /** The machine-readable code refining the type (top-level `reasonCode` member); see `describeReason`. */
  readonly reasonCode?: string;
  /** Field name to messages (validation-failed). Only real field maps; a bare list of messages is in `messages`. */
  readonly fieldErrors?: Record<string, string[]>;
  /** Messages not tied to a field: a bare `errors` list, such as the unmet password rules (password-rejected). */
  readonly messages?: string[];
  /** The resource's current version, when the refusal carries one (some refused writes do; a 412 does not). */
  readonly etag?: string;
  /** The request's correlation id, for a support reference. */
  readonly correlationId?: string;
  /** Onboarding: the earlier step to finish first (top-level `blockingStep` member of 409 `onboarding-out-of-order`). */
  readonly blockingStep?: string;
  /**
   * Onboarding: the webhooks a SendGrid connect refusal is about (`webhookHosts` of 409 `webhooks-would-be-replaced` and
   * `webhook-limit-reached`), host names only, read by the server in that request. `ours`: DealerDynamo's own webhook host.
   */
  readonly webhookHosts?: readonly WebhookHost[];
  /** A text refused for quiet hours (409 `quiet-hours`): the earliest instant it may be sent (ISO 8601, UTC). */
  readonly notBefore?: string;
  /** A send refused by the customer's consent: the consent rule's reason slug (the `reason` member, for example `sms-no-optin`). */
  readonly consentReason?: string;
  /** The customer's open visit that refused a walk-in (409 `customer-already-in-showroom`): ids and its arrival only. */
  readonly openVisit?: OpenVisitRef;

  constructor(status: number, message: string, details: ApiErrorDetails = {}) {
    super(message);
    this.status = status;
    if (details.type !== undefined) this.type = details.type;
    if (details.serverDetail !== undefined) this.serverDetail = details.serverDetail;
    if (details.reasonCode !== undefined) this.reasonCode = details.reasonCode;
    if (details.fieldErrors !== undefined) this.fieldErrors = details.fieldErrors;
    if (details.messages !== undefined) this.messages = details.messages;
    if (details.etag !== undefined) this.etag = details.etag;
    if (details.correlationId !== undefined) this.correlationId = details.correlationId;
    if (details.blockingStep !== undefined) this.blockingStep = details.blockingStep;
    if (details.webhookHosts !== undefined) this.webhookHosts = details.webhookHosts;
    if (details.notBefore !== undefined) this.notBefore = details.notBefore;
    if (details.consentReason !== undefined) this.consentReason = details.consentReason;
    if (details.openVisit !== undefined) this.openVisit = details.openVisit;
  }
}

/** The visit a customer is in the showroom for. */
export interface OpenVisitRef {
  visitId: string;
  /** ISO 8601, UTC. */
  arrivedAt: string;
  /** Null: the visit has no salesperson. */
  salespersonId: string | null;
}

/** One webhook a refusal names, by host only. */
export interface WebhookHost {
  host: string;
  ours: boolean;
}

export interface ApiErrorDetails {
  type?: string | undefined;
  serverDetail?: string | undefined;
  reasonCode?: string | undefined;
  fieldErrors?: Record<string, string[]> | undefined;
  messages?: string[] | undefined;
  etag?: string | undefined;
  correlationId?: string | undefined;
  blockingStep?: string | undefined;
  webhookHosts?: readonly WebhookHost[] | undefined;
  notBefore?: string | undefined;
  consentReason?: string | undefined;
  openVisit?: OpenVisitRef | undefined;
}

/**
 * Whether `error` is a write refused because someone else changed the record since it was read (412). Show the refusal with a
 * Reload action and keep what the person typed: never discard their input, and never retry the write with a newer version unasked.
 * The one exception: a CRM lead write is sent once more with the newer version when only the lead's first-response stamp (and so its
 * version) moved, which nobody chose (`withStampResend` in `features/crm/leads/leadWrites.ts`, CRM daily work final review B-I1).
 */
export function isStaleWrite(error: unknown): error is ApiError {
  return error instanceof ApiError && error.status === 412;
}

/**
 * Problem types that carry their reason in the type itself, with no `reasonCode` member: 409 `tenant-closed`, and the onboarding
 * refusals `onboarding-out-of-order` (from the step endpoint; the provisioning actions send a `reasonCode`), `onboarding-profile-missing`
 * and `onboarding-brand-registered`.
 */
const reasonTypes = ["tenant-closed", "onboarding-out-of-order", "onboarding-profile-missing", "onboarding-brand-registered"] as const;

/**
 * The reason code of a refusal, for `describeReason`: the `reasonCode` member when there is one, else the slug of a problem type
 * that is its own reason (409 `tenant-closed` from a Closed dealer has no `reasonCode`). Undefined when there is neither.
 */
export function reasonCodeOf(error: ApiError): string | undefined {
  return error.reasonCode ?? reasonTypes.find((slug) => error.type === problemType(slug));
}

/**
 * A request that got no response: the fetch itself failed (offline, DNS, connection reset). Queries retry these; an aborted
 * request stays an `AbortError` and is not one of these.
 */
export class NetworkError extends Error {
  override readonly name = "NetworkError";

  constructor(cause: unknown) {
    super("The server could not be reached. Check your connection and try again.", { cause });
  }
}

/** Builds an `ApiError` from a refused response and its parsed body (openapi-fetch's `error`). */
export function toApiError(response: Response, body: unknown): ApiError {
  const problem = isRecord(body) ? body : {};
  const type = text(problem["type"]);
  return new ApiError(response.status, messageFor(response.status, text(problem["title"])), {
    type,
    serverDetail: text(problem["detail"]),
    reasonCode: text(problem["reasonCode"]),
    fieldErrors: fieldErrorsOf(problem["errors"]),
    messages: messagesOf(problem["errors"]),
    etag: readEtag(response),
    correlationId: text(problem["correlationId"]),
    blockingStep: text(problem["blockingStep"]),
    webhookHosts: webhookHostsOf(problem["webhookHosts"]),
    notBefore: instantOf(problem["notBefore"]),
    consentReason: slugOf(problem["reason"]),
    openVisit: type === problemType("customer-already-in-showroom") ? openVisitOf(problem) : undefined,
  });
}

/** The visit named by a `customer-already-in-showroom` refusal; undefined unless each of its members has its shape. */
function openVisitOf(problem: Record<string, unknown>): OpenVisitRef | undefined {
  const uuid = (value: unknown) => (typeof value === "string" && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value) ? value : undefined);
  const visitId = uuid(problem["visitId"]);
  const arrivedAt = instantOf(problem["arrivedAt"]);
  const salespersonId = problem["salespersonId"] === null ? null : uuid(problem["salespersonId"]);
  return visitId === undefined || arrivedAt === undefined || salespersonId === undefined ? undefined : { visitId, arrivedAt, salespersonId };
}

/** An ISO 8601 instant the server wrote (`notBefore`), else undefined. */
function instantOf(value: unknown): string | undefined {
  return typeof value === "string" && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})$/.test(value) ? value : undefined;
}

/** A short machine slug (`reason`: `sms-no-optin`), else undefined: never free text. */
function slugOf(value: unknown): string | undefined {
  return typeof value === "string" && /^[a-z0-9]+(-[a-z0-9]+)*$/.test(value) && value.length <= 64 ? value : undefined;
}

/** The `webhookHosts` member when it is a list of `{host, ours}` (anything else in it is left out), else undefined. */
function webhookHostsOf(value: unknown): WebhookHost[] | undefined {
  if (!Array.isArray(value)) return undefined;
  return value.flatMap((item: unknown) =>
    isRecord(item) && typeof item["host"] === "string" && item["host"] !== "" ? [{ host: item["host"], ours: item["ours"] === true }] : [],
  );
}

/**
 * The message to show. Statuses with a fixed meaning get plain wording; otherwise the problem's title, a short summary the API
 * writes itself (it never includes a request body, though a title may name an id from the request's path); otherwise wording for
 * the status.
 */
function messageFor(status: number, title: string | undefined): string {
  switch (status) {
    case 412:
      return "Someone else changed this record after you opened it.";
    case 428:
      return "This change needs the record's current version. Reload it and try again.";
    case 401:
      return title ?? "Your session has ended. Sign in again.";
    default:
      if (status >= 500) {
        return "Something went wrong on our side. Try again in a few minutes.";
      }
      return title ?? (status === 403 ? "You do not have access to this." : status === 404 ? "This was not found." : "The request was refused.");
  }
}

/** A bare `errors` list (password-rejected), else undefined. */
function messagesOf(errors: unknown): string[] | undefined {
  if (!Array.isArray(errors)) {
    return undefined;
  }
  const messages = errors.filter((m): m is string => typeof m === "string");
  return messages.length > 0 ? messages : undefined;
}

/** `errors` as field to messages: the API writes one message per field, ASP.NET's own validation a list. */
function fieldErrorsOf(errors: unknown): Record<string, string[]> | undefined {
  if (!isRecord(errors)) {
    return undefined;
  }
  const result: Record<string, string[]> = {};
  for (const [field, value] of Object.entries(errors)) {
    if (typeof value === "string") {
      result[field] = [value];
    } else if (Array.isArray(value)) {
      const messages = value.filter((m): m is string => typeof m === "string");
      if (messages.length > 0) result[field] = messages;
    }
  }
  return Object.keys(result).length > 0 ? result : undefined;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function text(value: unknown): string | undefined {
  return typeof value === "string" && value !== "" ? value : undefined;
}
