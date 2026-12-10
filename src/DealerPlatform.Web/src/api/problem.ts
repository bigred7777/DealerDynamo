import { readEtag } from "./etag";

/** The base of the API's problem type URIs: https://dealer-platform/errors/{slug}. */
const problemTypeBase = "https://dealer-platform/errors/";

/** The full problem type URI for a slug, as the API writes it in `type`. */
export function problemType(slug: string): string {
  return problemTypeBase + slug;
}

/**
 * A refused API request: the status, the problem details the API sent (RFC 9457) and the response's `ETag`.
 * `message` is safe to show: it comes from the status or the problem's fixed title, never from a request body or raw response text.
 */
export class ApiError extends Error {
  override readonly name = "ApiError";
  readonly status: number;
  /** The problem type URI, such as https://dealer-platform/errors/precondition-failed. */
  readonly type?: string;
  /** The machine-readable code refining the type (top-level `reasonCode` member); see `describeReason`. */
  readonly reasonCode?: string;
  /** Field name to messages (validation-failed); the unmet password rules go under `password` (password-rejected). */
  readonly fieldErrors?: Record<string, string[]>;
  /** The resource's current version, when the refusal carries one (some refused writes do; a 412 does not). */
  readonly etag?: string;
  /** The request's correlation id, for a support reference. */
  readonly correlationId?: string;

  constructor(status: number, message: string, details: ApiErrorDetails = {}) {
    super(message);
    this.status = status;
    if (details.type !== undefined) this.type = details.type;
    if (details.reasonCode !== undefined) this.reasonCode = details.reasonCode;
    if (details.fieldErrors !== undefined) this.fieldErrors = details.fieldErrors;
    if (details.etag !== undefined) this.etag = details.etag;
    if (details.correlationId !== undefined) this.correlationId = details.correlationId;
  }
}

export interface ApiErrorDetails {
  type?: string | undefined;
  reasonCode?: string | undefined;
  fieldErrors?: Record<string, string[]> | undefined;
  etag?: string | undefined;
  correlationId?: string | undefined;
}

/**
 * Whether `error` is a write refused because someone else changed the record since it was read (412). Show the refusal with a
 * Reload action and keep what the person typed: never discard their input, and never retry the write with a newer version unasked.
 */
export function isStaleWrite(error: unknown): error is ApiError {
  return error instanceof ApiError && error.status === 412;
}

/** Builds an `ApiError` from a refused response and its parsed body (openapi-fetch's `error`). */
export function toApiError(response: Response, body: unknown): ApiError {
  const problem = isRecord(body) ? body : {};
  const type = text(problem["type"]);
  return new ApiError(response.status, messageFor(response.status, text(problem["title"])), {
    type,
    reasonCode: text(problem["reasonCode"]),
    fieldErrors: fieldErrorsOf(problem["errors"]),
    etag: readEtag(response),
    correlationId: text(problem["correlationId"]),
  });
}

/**
 * The message to show. Statuses with a fixed meaning get plain wording; otherwise the problem's title, which the API keeps to a
 * fixed summary of the problem type (never a submitted value); otherwise wording for the status.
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

/** `errors` as field to messages: the API writes one message per field, ASP.NET's own validation a list, password-rejected a bare list. */
function fieldErrorsOf(errors: unknown): Record<string, string[]> | undefined {
  if (Array.isArray(errors)) {
    const messages = errors.filter((m): m is string => typeof m === "string");
    return messages.length > 0 ? { password: messages } : undefined;
  }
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
