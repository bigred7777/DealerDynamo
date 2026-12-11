import { useQueryClient, type QueryClient, type QueryKey } from "@tanstack/react-query";
import { useCallback, useEffect, useRef } from "react";
import type { ApiClient } from "../../api/client";
import { ApiError, reasonCodeOf, toApiError, type WebhookHost } from "../../api/problem";
import { currentSessionGeneration, isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useActionStore, type TaggedOutcome } from "./actionStore";
import { stateWords, wordsForServerStatus } from "./onboardingStatus";
import type { OnboardingTrack, TrackView } from "./types";
import { onboardingKey, type OnboardingData } from "./useOnboarding";

/**
 * How a provisioning action ended, for `ActionOutcome`:
 * - `done`: 200; `data` is what the server answered. `already`: a fresh read just before sending showed the step already under way
 *   (`RunOptions.alreadyUnderWay`), so nothing was sent (`data` undefined): someone else got there first.
 * - `unconfirmed`: no answer, or a 5xx without a reason code: it may or may not have happened.
 * - `busy`: another action of this dealer was running (409 `provisioning-busy`).
 * - `stale`: 412 or 428 (an action that carried a version, such as business details sent with it).
 * - `forbidden`: 403.
 * - `refused`: any other refusal, with its code (a 502 or 503 with a code is a known answer, not "unconfirmed"), the step to finish
 *   first (`blockingStep`), field errors for the caller's form, and the safe message.
 */
export type ActionOutcome<TData> =
  | { kind: "done"; data: TData | undefined; already: boolean }
  | { kind: "unconfirmed" }
  | { kind: "busy" }
  | { kind: "stale" }
  | { kind: "forbidden" }
  | {
      kind: "refused";
      status: number;
      code: string | undefined;
      blockingStep: string | undefined;
      fieldErrors: Record<string, string[]> | undefined;
      message: string;
      /** The webhooks a SendGrid connect refusal names (host names only), when it names any. */
      webhookHosts?: readonly WebhookHost[] | undefined;
    };

/** What `send` returns: an openapi-fetch result. */
export interface SendResult<TData> {
  data?: TData | undefined;
  error?: unknown;
  response: Response;
}

/**
 * The step an action belongs to: its key (`stepKey`), its title (for the announcement when it ends on another step), and where the
 * server keeps it (`track`, `rooftopId`, `serverStep`; null for a step that is not a server step), to note its state after the action.
 */
export interface ActionOwner {
  key: string;
  title: string;
  track: OnboardingTrack;
  rooftopId: string | null;
  serverStep: string | null;
}

export interface ProvisioningActionOptions<TVariables, TData> {
  tenantId: string;
  owner: ActionOwner;
  /** Makes the one request, through the `api` it is handed. */
  send: (api: ApiClient, variables: TVariables) => Promise<SendResult<TData>>;
  /** More queries to re-read after the action (for example the connections after the Twilio account step). */
  alsoRefresh?: readonly QueryKey[] | undefined;
  /**
   * How long to wait for a read before giving up (default 30 seconds): the read just before sending (nothing is sent then) and the
   * re-read after the action (the step is released anyway).
   */
  rereadTimeoutMs?: number | undefined;
  /** Called with the server's answer as soon as it is known, before the re-read (not for a run that was not sent). */
  onAnswer?: ((outcome: ActionOutcome<TData>) => void) | undefined;
}

export const rereadTimeoutMs = 30_000;

/**
 * Reads `queryKey` again and says whether that gave fresh data: true only when the query's data was replaced by a successful read after
 * this call began (`dataUpdateCount` went up). A failed read, a read that was cancelled (the page that watched the query was left, so
 * TanStack Query cancelled the fetch and put the old state back) and a query nobody watches (`refetchQueries` then fetches nothing) all
 * leave the old data in place, which must never be taken for a fresh read before sending.
 */
export async function freshRead(queryClient: QueryClient, queryKey: QueryKey): Promise<boolean> {
  const before = queryClient.getQueryState(queryKey)?.dataUpdateCount ?? 0;
  await queryClient.refetchQueries({ queryKey });
  const after = queryClient.getQueryState(queryKey);
  return after !== undefined && after.status !== "error" && after.dataUpdateCount > before;
}

/** A read raced against a timeout (default 30 seconds): "timeout" when it did not finish in time (it goes on, unawaited). */
export async function boundedRead<T>(read: Promise<T>, timeoutMs = rereadTimeoutMs): Promise<T | "timeout"> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      read,
      new Promise<"timeout">((resolve) => {
        timer = setTimeout(() => {
          resolve("timeout");
        }, timeoutMs);
      }),
    ]);
  } finally {
    clearTimeout(timer);
  }
}

export interface RunOptions {
  /**
   * "Someone else got there first": the onboarding is read again before sending, and when this says the step is already under way
   * (waiting or done), nothing is sent and the outcome is `done` with `already`. Leave it out for a deliberate re-run (a messaging
   * service's new webhook key, another test text).
   */
  alreadyUnderWay?: ((tracks: readonly TrackView[]) => boolean) | undefined;
  /**
   * The same for a step that is not a server step (the Twilio account: its connection): reads what it needs itself. "unread": the
   * read failed or did not finish in time, so whether it is done cannot be told: nothing is sent, and the outcome says so
   * (`connections-unread`).
   */
  alreadyDone?: (() => Promise<boolean | "unread">) | undefined;
  /**
   * Whether what the person pressed on is still what the server has (an own-domain check: the domain requested then is still the one
   * requested), in freshly read tracks: the onboarding is read again before sending (a failed read sends nothing), and when this says
   * no, nothing is sent and the outcome says so (`own-domain-changed`).
   */
  stillShown?: ((tracks: readonly TrackView[]) => boolean) | undefined;
  /** What the run is about (kept with its outcome as `TaggedOutcome.about`), for a step whose subject can change under it. */
  about?: string | undefined;
  /**
   * The session the person's press was made in (`currentSessionGeneration()` read at the press), when the caller read something
   * before calling `run`. Default: the session when `run` is called. Nothing is sent once another session has begun.
   */
  session?: number | undefined;
}

const noKeys: readonly QueryKey[] = [];

/** Turns a refusal or failure into an outcome (never `done`). */
export function classifyFailure(error: unknown): ActionOutcome<never> {
  if (!(error instanceof ApiError)) return { kind: "unconfirmed" };
  const code = reasonCodeOf(error);
  if (error.status >= 500 && code === undefined) return { kind: "unconfirmed" };
  if (code === "provisioning-busy") return { kind: "busy" };
  if (error.status === 412 || error.status === 428) return { kind: "stale" };
  if (error.status === 403) return { kind: "forbidden" };
  return {
    kind: "refused",
    status: error.status,
    code,
    blockingStep: error.blockingStep,
    fieldErrors: error.fieldErrors,
    message: error.message,
    ...(error.webhookHosts === undefined ? {} : { webhookHosts: error.webhookHosts }),
  };
}

function statusOf(data: unknown): string | undefined {
  if (typeof data !== "object" || data === null || !("status" in data)) return undefined;
  const value: unknown = data.status;
  return typeof value === "string" ? value : undefined;
}

/**
 * A provisioning action of the onboarding (texting and email actions, and the connection writes of the bring-your-own account steps):
 * no version check, so it is guarded instead.
 * - One run per step at a time, across remounts (the wizard's action store): `run` while one is going does nothing and resolves
 *   undefined. Sent once, never retried.
 * - A read before sending (`alreadyUnderWay`, `alreadyDone`) that fails or does not finish in time sends nothing. The session is read
 *   at the press: when another session began meanwhile, nothing is sent and nothing is recorded. The variables are kept by nothing once the run is over (the mutation is reset as it
 *   settles, and `gcTime: 0`).
 * - `busy` covers the request and the re-read after it: the onboarding (and `alsoRefresh`) are read again and awaited before the
 *   outcome is recorded and the step released, so the button never comes back on data from before the run.
 * - The outcome is the owner step's: it shows on that step only; if the person moved to another step meanwhile, it is announced and
 *   waits for them (see `ActionStore`). A run whose session ended records nothing.
 * Use one per step component (each with its own `owner`).
 */
export function useProvisioningAction<TVariables, TData>({
  tenantId,
  owner,
  send,
  alsoRefresh = noKeys,
  rereadTimeoutMs: timeoutMs = rereadTimeoutMs,
  onAnswer,
}: ProvisioningActionOptions<TVariables, TData>) {
  const queryClient = useQueryClient();
  const store = useActionStore();
  // The latest callback, read when the answer comes (not a dependency of `run`).
  const onAnswerRef = useRef(onAnswer);
  useEffect(() => {
    onAnswerRef.current = onAnswer;
  });
  const mutation = useAppMutation({
    gcTime: 0,
    mutationFn: async (variables: TVariables, { api }) => {
      const { data, error, response } = await send(api, variables);
      if (!response.ok) throw toApiError(response, error);
      return data;
    },
  });
  const { mutateAsync, reset } = mutation;
  const { key, title, track, rooftopId, serverStep } = owner;

  const run = useCallback(
    async (
      variables: TVariables,
      { alreadyUnderWay, alreadyDone, stillShown, about, session = currentSessionGeneration() }: RunOptions = {},
    ): Promise<ActionOutcome<TData> | undefined> => {
      if (!store.begin(key)) return undefined;
      const finishWith = (outcome: ActionOutcome<TData> | undefined, extra: { signature?: string | undefined; unread?: boolean; unreadAfter?: number | undefined } = {}) => {
        store.finish(key, title, outcome, { ...extra, about });
      };
      const refusal = (code: string): ActionOutcome<TData> => ({ kind: "refused", status: 0, code, blockingStep: undefined, fieldErrors: undefined, message: "" });
      const bounded = <T>(read: Promise<T>) => boundedRead(read, timeoutMs);
      // Any failure while reading before sending (a read that throws, a check that throws) sends nothing and releases the step.
      try {
        if (alreadyDone !== undefined) {
          const done = await bounded(alreadyDone().catch(() => "unread" as const));
          if (done === "unread" || done === "timeout") {
            const unread = refusal("connections-unread");
            finishWith(unread);
            return unread;
          }
          if (done) {
            const already: ActionOutcome<TData> = { kind: "done", data: undefined, already: true };
            finishWith(already);
            return already;
          }
        }
        if (alreadyUnderWay !== undefined || stillShown !== undefined) {
          // Not every action answers a step already under way with its stored state (a test text sends another message, the number
          // step buys another number, the own-domain step re-points the domain, a webhook key is rotated): when the read fails, is
          // cancelled or does not finish in time, whether someone else got there first cannot be told, so nothing is sent.
          const fresh = await bounded(freshRead(queryClient, onboardingKey(tenantId)));
          if (fresh !== true) {
            const unread = refusal("onboarding-unread");
            finishWith(unread);
            return unread;
          }
          const tracks = queryClient.getQueryData<OnboardingData>(onboardingKey(tenantId))?.tracks;
          if (stillShown !== undefined && (tracks === undefined || !stillShown(tracks))) {
            const changed = refusal("own-domain-changed");
            finishWith(changed);
            return changed;
          }
          if (tracks !== undefined && alreadyUnderWay?.(tracks) === true) {
            const already: ActionOutcome<TData> = { kind: "done", data: undefined, already: true };
            finishWith(already);
            return already;
          }
        }
      } catch {
        const unread = refusal("onboarding-unread");
        finishWith(unread);
        return unread;
      }
      if (session !== currentSessionGeneration()) {
        // The session the press was made in ended (and perhaps another began) while reading: the action is not sent under another one.
        finishWith(undefined);
        return undefined;
      }
      let result: ActionOutcome<TData> | undefined;
      try {
        const data = await mutateAsync(variables);
        result = { kind: "done", data, already: false };
      } catch (error) {
        if (!isSessionEnded(error)) result = classifyFailure(error);
      } finally {
        // The variables can be personal data (a test email's address, a test text's number): the mutation cache keeps nothing of
        // the run once it settled (the outcome is the action store's).
        reset();
      }
      if (result !== undefined) {
        try {
          onAnswerRef.current?.(result);
        } catch {
          // The caller's extra work failed; the run still records its outcome and releases the step (never left busy).
        }
      }
      if (result !== undefined) {
        // The person hears this result from its banner: the rail need not announce the status it leads to.
        const words =
          result.kind === "done"
            ? wordsForServerStatus(statusOf(result.data))
            : result.kind === "refused" && result.code !== undefined && (result.status === 422 || result.status >= 500)
              ? stateWords.needsAttention
              : undefined;
        if (words !== undefined) store.expectChange(key, words);
      }
      if (result === undefined) {
        finishWith(undefined);
        return undefined;
      }
      // The re-read, bounded: past the timeout the step is released and the outcome says the status could not be read again yet.
      let timer: ReturnType<typeof setTimeout> | undefined;
      const landed = await Promise.race([
        // "all": read again even while no wizard is on screen (the person is on another tab), so the outcome's note of the step is right.
        Promise.all([onboardingKey(tenantId), ...alsoRefresh].map((queryKey) => queryClient.invalidateQueries({ queryKey, refetchType: "all" }))).then(() => true),
        new Promise<boolean>((resolve) => {
          timer = setTimeout(() => {
            resolve(false);
          }, timeoutMs);
        }),
      ]);
      clearTimeout(timer);
      let signature: string | undefined;
      if (landed && serverStep !== null) {
        const tracks = queryClient.getQueryData<OnboardingData>(onboardingKey(tenantId))?.tracks ?? [];
        const latest = tracks.find((t) => t.track === track)?.units.find((u) => u.rooftopId === rooftopId)?.steps.find((s) => s.step === serverStep);
        signature = latest === undefined ? undefined : `${latest.status}|${latest.updatedAt ?? ""}`;
      }
      finishWith(result, {
        signature,
        unread: !landed,
        unreadAfter: landed ? undefined : queryClient.getQueryData<OnboardingData>(onboardingKey(tenantId))?.serial,
      });
      return result;
    },
    [store, key, title, track, rooftopId, serverStep, mutateAsync, reset, queryClient, tenantId, alsoRefresh, timeoutMs],
  );

  const shown = useCallback(
    (serial: number) => {
      store.shown(key, serial);
    },
    [store, key],
  );
  const clear = useCallback(() => {
    store.clear(key);
  }, [store, key]);

  const outcome: TaggedOutcome | undefined = store.outcome(key);
  return { run, busy: store.busy(key), outcome, shown, clear };
}
