import { ApiError, NetworkError, problemType, toApiError } from "../../api/problem";

/** What an account request came to: its data, or the refusal (undefined when no response came back). */
export type Outcome<T> = { ok: true; data: T } | { ok: false; error: ApiError | undefined; message: string };

export const rateLimitedMessage = "There have been too many attempts. Wait a few minutes, then try again.";
const fallbackMessage = "Something went wrong. Try again.";

/**
 * Awaits an `api` call and sorts the answer. Never throws for a refusal or a failed fetch, so form handlers can show the result on
 * the page. The `message` is safe to show and never contains anything the person typed.
 */
export async function send<T>(request: Promise<{ data?: T; error?: unknown; response: Response }>): Promise<Outcome<T>> {
  try {
    const { data, error, response } = await request;
    if (response.ok) {
      return { ok: true, data: data as T };
    }
    const refusal = toApiError(response, error);
    return { ok: false, error: refusal, message: generalMessage(refusal) };
  } catch (error) {
    return { ok: false, error: undefined, message: error instanceof NetworkError ? error.message : fallbackMessage };
  }
}

/** Whether `error` is a refusal of the given problem type (by its slug, such as "invalid-code"). */
export function isProblem(error: ApiError | undefined, slug: string): boolean {
  return error?.type === problemType(slug);
}

/** Wording for a refusal a page has no special words for. */
function generalMessage(error: ApiError): string {
  if (error.status === 429) return rateLimitedMessage;
  if (error.status >= 500) return error.message;
  return fallbackMessage;
}
