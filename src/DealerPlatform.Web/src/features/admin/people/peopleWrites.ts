import { useQueryClient } from "@tanstack/react-query";
import type { components } from "../../../api/schema";
import { ApiError, problemType, toApiError } from "../../../api/problem";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminMutation } from "../area/useAdminMutation";
import { refusalWords } from "./peopleWords";
import { peopleListKey } from "./usePeople";

export type InviteBody = components["schemas"]["AdminInvitePersonRequest"];
export type UpdateBody = components["schemas"]["AdminUpdatePersonRequest"];
export type InvitedPerson = components["schemas"]["AdminInvitedPersonView"];
export type UpdatedPerson = components["schemas"]["AdminPersonView"];

/**
 * What a People write answered. A refusal carries the `ApiError` and, read here rather than widening `ApiError`: the existing person's id
 * of a 409 `person-address-in-use` (a UUID, else left out) and the `Retry-After` of a 429 in whole seconds. No answer at all (the network)
 * is thrown, as for every write.
 */
export type WriteOutcome<T> =
  { ok: true; data: T } | { ok: false; error: ApiError; personId?: string | undefined; retryAfterSeconds?: number | undefined };

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function refused<T>(response: Response, body: unknown): WriteOutcome<T> {
  const error = toApiError(response, body);
  const raw = typeof body === "object" && body !== null ? (body as Record<string, unknown>)["personId"] : undefined;
  const personId = typeof raw === "string" && uuid.test(raw) ? raw : undefined;
  const header = response.headers.get("Retry-After")?.trim() ?? "";
  const retryAfterSeconds = /^\d+$/.test(header) ? Number(header) : undefined;
  return { ok: false, error, personId, retryAfterSeconds };
}

/** How a refusal is explained on the People pages. */
export type RefusalKind =
  | "fields"
  | "addressInUse"
  | "rateLimited"
  | "forbidden"
  | "busy"
  | "notFound"
  | "cannotChangeYourself"
  | "lastAdministrator"
  | "notInvitable"
  | "notJoined"
  | "emailFailed"
  | "unconfirmed"
  | "other";

const is = (error: ApiError, slug: string) => error.type === problemType(slug);

export function refusalKind(error: ApiError): RefusalKind {
  if (error.status === 400 && is(error, "validation-failed") && error.fieldErrors !== undefined) return "fields";
  if (is(error, "person-address-in-use")) return "addressInUse";
  if (error.status === 429) return "rateLimited";
  if (is(error, "cannot-change-yourself")) return "cannotChangeYourself";
  if (is(error, "last-administrator")) return "lastAdministrator";
  if (is(error, "person-not-invitable")) return "notInvitable";
  if (is(error, "person-not-joined")) return "notJoined";
  if (error.status === 502 && is(error, "invite-email-failed")) return "emailFailed";
  if (error.status === 403) return "forbidden";
  if (error.status === 404) return "notFound";
  // The dealership's People lock was busy: the server changed nothing.
  if (error.status === 503 && is(error, "service-unavailable")) return "busy";
  if (error.status >= 500) return "unconfirmed";
  return "other";
}

/**
 * The toast for a write whose answer came after its page was left (the page can no longer say it): its `done` words when it worked (in
 * `doneTone`: a warning for a two-factor reset whose email could not be sent, which still stands); a new
 * invitation whose email failed (only for `invitation`, a 502 `invite-email-failed`); not made for a definite refusal (4xx, and a 503
 * `service-unavailable`, the server's only 503 here: the People lock timed out or three deadlocks, both rolled back); otherwise
 * (no answer, or a server error, whose change may have been committed) that it could not be confirmed.
 */
export function leftPageToast(
  outcome: WriteOutcome<unknown> | undefined,
  name: string,
  done: string,
  invitation: boolean,
  doneTone: "neutral" | "warn" = "neutral",
): { text: string; tone: "neutral" | "warn" | "bad" } {
  if (outcome?.ok === true) return { text: done, tone: doneTone };
  if (outcome === undefined) return { text: refusalWords.leftUnknown(name), tone: "bad" };
  if (invitation && refusalKind(outcome.error) === "emailFailed") return { text: refusalWords.leftEmailFailed(name), tone: "warn" };
  if (outcome.error.status >= 400 && outcome.error.status < 500) return { text: refusalWords.left(name), tone: "bad" };
  // The dealership's People lock was busy (or three deadlocks in a row): the server rolled everything back, so nothing was made.
  if (refusalKind(outcome.error) === "busy") return { text: refusalWords.left(name), tone: "bad" };
  return { text: refusalWords.leftUnknown(name), tone: "bad" };
}

/** After any People write that got an answer (or none), the list is read again: the page shows what is stored now. */
function useRereadPeople() {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  return () => queryClient.invalidateQueries({ queryKey: peopleListKey(area) });
}

/** `POST /api/admin/people`. The variables hold a name and an address: `useAdminMutation` keeps nothing once the run is over. */
export function useInvitePerson() {
  const reread = useRereadPeople();
  return useAdminMutation({
    mutationFn: async (body: InviteBody, { api }): Promise<WriteOutcome<InvitedPerson>> => {
      const { data, error, response } = await api.POST("/api/admin/people", { body });
      return response.ok && data !== undefined ? { ok: true, data } : refused(response, error);
    },
    onSettled: () => {
      void reread();
    },
  });
}

/** `PUT /api/admin/people/{id}`. */
export function useUpdatePerson() {
  const reread = useRereadPeople();
  return useAdminMutation({
    mutationFn: async ({ id, body }: { id: string; body: UpdateBody }, { api }): Promise<WriteOutcome<UpdatedPerson>> => {
      const { data, error, response } = await api.PUT("/api/admin/people/{id}", { params: { path: { id } }, body });
      return response.ok && data !== undefined ? { ok: true, data } : refused(response, error);
    },
    onSettled: () => {
      void reread();
    },
  });
}

/**
 * The writes without a body: send the invitation (send again, invite again), deactivate (withdraw), reactivate, and reset two-factor
 * (`POST .../two-factor-reset`, whose answer says whether the email telling the person was sent; the others answer nothing).
 */
export type PersonAction = "invitation" | "deactivate" | "reactivate" | "twoFactorReset";
export type PersonNotice = components["schemas"]["AdminPersonNoticeView"];
/** What a person action answered when it worked: the reset's notice, else nothing. */
export type PersonActionData = PersonNotice | null;

export function usePersonAction() {
  const reread = useRereadPeople();
  return useAdminMutation({
    mutationFn: async ({ id, action }: { id: string; action: PersonAction }, { api }): Promise<WriteOutcome<PersonActionData>> => {
      const init = { params: { path: { id } } };
      if (action === "twoFactorReset") {
        const { data, error, response } = await api.POST("/api/admin/people/{id}/two-factor-reset", init);
        return response.ok && data !== undefined ? { ok: true, data } : refused(response, error);
      }
      const { error, response } =
        action === "invitation"
          ? await api.POST("/api/admin/people/{id}/invitation", init)
          : action === "deactivate"
            ? await api.POST("/api/admin/people/{id}/deactivate", init)
            : await api.POST("/api/admin/people/{id}/reactivate", init);
      return response.ok ? { ok: true, data: null } : refused(response, error);
    },
    onSettled: () => {
      void reread();
    },
  });
}
