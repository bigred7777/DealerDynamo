import { useQueryClient, type DefaultError, type MutationFunctionContext, type UseMutationResult } from "@tanstack/react-query";
import type { FetchResponse, MaybeOptionalInit } from "openapi-fetch";
import { useCallback, useLayoutEffect, useMemo, useState } from "react";
import type { ApiClient, ClientPaths } from "../../../api/client";
import {
  impersonationHeaderAllowList,
  impersonationHeaders,
  ImpersonationHeaderError,
  isImpersonationHeaderName,
} from "../../../api/impersonation";
import { toApiError } from "../../../api/problem";
import { useAppMutation, type AppMutationOptions } from "../../../api/useAppMutation";
import { useAdminArea, type AdminAreaContextValue } from "./AdminAreaContext";
import { adminPrefix, AdminAreaLeftError, isAdminPrefixMounted, isRunCurrent, noteRun, type AdminPrefix, type RunNote } from "./adminKeys";
import { sessionEndReasonOf } from "./sessionEnd";

/** The area's writes: a setting change, the dealer's clear of a store's value, and the dealer's provider keys. */
export type AdminPutPath = "/api/settings/{key}" | "/api/admin/connections/{connectionId}/secret";
export type AdminDeletePath = "/api/settings/{key}";

const areaWrites: readonly { method: "PUT" | "DELETE"; path: string }[] = [
  { method: "PUT", path: "/api/settings/{key}" },
  { method: "PUT", path: "/api/admin/connections/{connectionId}/secret" },
  { method: "DELETE", path: "/api/settings/{key}" },
];

type AnyMedia = `${string}/${string}`;
type AdminWrite<Paths extends keyof ClientPaths, M extends "put" | "delete"> = <P extends Paths, Init extends MaybeOptionalInit<ClientPaths[P], M>>(
  url: P,
  init: Init & { headers?: never },
) => Promise<FetchResponse<Extract<ClientPaths[P][M], Record<string | number, unknown>>, Init, AnyMedia>>;

/**
 * The client a mutation function of the area writes with: only the area's three writes, bound to the session `mutate()` was called
 * in (it wraps the client `useAppMutation` hands over). In view-as mode only `PUT /api/settings/{key}` is sent, with the two
 * impersonation headers; the clear and the key write are refused before anything is sent (`NotWhileViewingError`). The headers are
 * the hook's: a request naming either is refused (`ImpersonationHeaderError`).
 */
export interface AdminApi {
  PUT: AdminWrite<AdminPutPath, "put">;
  DELETE: AdminWrite<AdminDeletePath, "delete">;
}

/** A write staff may not make while viewing as the dealer. Thrown before anything is sent; the fixed message names nothing. */
export class NotWhileViewingError extends Error {
  override readonly name = "NotWhileViewingError";

  constructor() {
    super("This change cannot be made while viewing as the dealer.");
  }
}

/** What an area mutation function is called with besides its variables: TanStack Query's context and the area's client. */
export interface AdminMutationContext extends MutationFunctionContext {
  api: AdminApi;
}

/**
 * The only options a screen may give: the mutation function and the four callbacks, and `meta`. Everything else is the hook's:
 * `gcTime` 0 (variables, such as setting values and provider keys, do not stay in the mutation cache), no `mutationKey` (so no
 * `setMutationDefaults` applies), and `useAppMutation`'s own rules (no retry, network mode "always").
 */
export interface AdminMutationOptions<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown>
  extends Pick<AppMutationOptions<TData, TError, TVariables, TOnMutateResult>, "onMutate" | "onSuccess" | "onError" | "onSettled" | "meta"> {
  mutationFn: (variables: TVariables, context: AdminMutationContext) => Promise<TData>;
}

interface LooseInit {
  params?: { header?: Record<string, unknown> } & Record<string, unknown>;
  [option: string]: unknown;
}
type LooseResult = { data?: unknown; error?: unknown; response: Response };
type LooseWrite = (url: string, init: LooseInit) => Promise<LooseResult>;

/**
 * The boundary of this file, both ways: openapi-fetch's typed methods cannot be called with a path that is a type parameter, so the
 * session's client is used here as `LooseWrite` (same function, path as a string), and the checked wrapper is handed to screens
 * as `AdminApi`, whose types are openapi-fetch's own for the three paths.
 */
function adminApi(api: ApiClient, area: AdminAreaContextValue, live: () => boolean): AdminApi {
  const write =
    (method: "PUT" | "DELETE", inner: LooseWrite): LooseWrite =>
    async (url, init) => {
      if (!areaWrites.some((w) => w.method === method && w.path === url)) {
        throw new Error("The area writes only to its own endpoints.");
      }
      const header = init.params?.header ?? {};
      if (Object.keys(header).some(isImpersonationHeaderName)) {
        throw new ImpersonationHeaderError();
      }
      let sent = init;
      if (area.mode === "viewAs") {
        if (!impersonationHeaderAllowList.some((entry) => entry.method === method && entry.path === url)) {
          throw new NotWhileViewingError();
        }
        sent = { ...init, params: { ...init.params, header: { ...header, ...impersonationHeaders(area.tenantId, area.sessionId) } } };
      }
      const result = await inner(url, sent);
      if (!result.response.ok && live()) {
        const reason = sessionEndReasonOf(toApiError(result.response, result.error));
        if (reason !== undefined) {
          area.onSessionLost(reason);
        }
      }
      return result;
    };
  const checked = {
    PUT: write("PUT", api.PUT as unknown as LooseWrite),
    DELETE: write("DELETE", api.DELETE as unknown as LooseWrite),
  };
  return checked as unknown as AdminApi;
}

/** Per hook instance: the area its page shows now. */
const shownPrefixes = new WeakMap<object, AdminPrefix>();

/** Per mutation run (TanStack Query's context object): the area it started in and that area's removal count. */
const runNotes = new WeakMap<object, RunNote>();

function whileRunIsCurrent<Arguments extends unknown[], Result>(
  callback: (...rest: Arguments) => Result,
  isCurrent: (context: unknown) => boolean,
): (...rest: Arguments) => Result | undefined {
  return (...rest) => (isCurrent(rest.at(-1)) ? callback(...rest) : undefined);
}

/** Per-call callbacks (`mutate(variables, { onSuccess })`): kept only while `isCurrent`. */
function guardCallOptions(options: unknown, isCurrent: () => boolean): unknown {
  if (typeof options !== "object" || options === null) return options;
  const guarded: Record<string, unknown> = {};
  for (const [name, value] of Object.entries(options)) {
    guarded[name] =
      typeof value === "function"
        ? (...rest: unknown[]) => (isCurrent() ? (value as (...args: unknown[]) => unknown)(...rest) : undefined)
        : value;
  }
  return guarded;
}

/** `mutate`'s arguments (variables, then per-call options) with the per-call callbacks guarded; as `useAppMutation` does. */
function guardArguments<Rest extends unknown[]>(rest: Rest, isCurrent: () => boolean): Rest {
  const [variables, callOptions] = rest as unknown as [unknown, unknown];
  const guarded = guardCallOptions(callOptions, isCurrent);
  return (guarded === undefined ? [variables] : [variables, guarded]) as unknown as Rest;
}

/**
 * `useAppMutation` for the area: the mutation function is handed an `AdminApi` (see there) in place of the full client, and only
 * `AdminMutationOptions` are taken. Everything `useAppMutation` does for a session that ends still holds. In addition, a run
 * belongs to the area it was started in (its prefix: mode, dealer, session). Once the area on screen is another one (the page
 * stayed mounted while only the dealer, session or mode changed) or that area's data was removed (left, stopped):
 * - a run that has not started yet sends nothing (`AdminAreaLeftError`);
 * - none of the hook's or the per-call callbacks of an earlier run runs, so nothing can write its data into another area's cache;
 * - `mutateAsync` rejects with `AdminAreaLeftError` (`isAdminAreaLeft`): show nothing for it.
 * A refusal carrying a session end reason calls the area's `onSessionLost`; writes are never retried.
 */
export function useAdminMutation<TData = unknown, TError = DefaultError, TVariables = void, TOnMutateResult = unknown>(
  options: AdminMutationOptions<TData, TError, TVariables, TOnMutateResult>,
): UseMutationResult<TData, TError, TVariables, TOnMutateResult> {
  const area = useAdminArea();
  const queryClient = useQueryClient();
  const { mode, tenantId, sessionId } = area;
  const prefix = useMemo(() => adminPrefix({ mode, tenantId, sessionId }), [mode, tenantId, sessionId]);
  // The area this hook's page shows now, for callbacks that run after later renders (kept outside React state: callbacks read it
  // when they run, never during render).
  const [instance] = useState(() => ({}));
  useLayoutEffect(() => {
    shownPrefixes.set(instance, prefix);
  }, [instance, prefix]);
  const shown = useCallback(() => shownPrefixes.get(instance) ?? prefix, [instance, prefix]);
  const { mutationFn, onMutate, onSuccess, onError, onSettled, meta } = options;
  const current = (note: RunNote) => isRunCurrent(queryClient, note, shown());
  const runIsCurrent = (context: unknown) => {
    const note = typeof context === "object" && context !== null ? runNotes.get(context) : undefined;
    return note === undefined ? isAdminPrefixMounted(queryClient, shown()) : current(note);
  };
  const result = useAppMutation<TData, TError, TVariables, TOnMutateResult>({
    gcTime: 0,
    ...(meta === undefined ? {} : { meta }),
    onMutate: (variables, context) => {
      runNotes.set(context, noteRun(queryClient, prefix));
      return onMutate === undefined ? (undefined as TOnMutateResult) : onMutate(variables, context);
    },
    ...(onSuccess === undefined ? {} : { onSuccess: whileRunIsCurrent(onSuccess, runIsCurrent) }),
    ...(onError === undefined ? {} : { onError: whileRunIsCurrent(onError, runIsCurrent) }),
    ...(onSettled === undefined ? {} : { onSettled: whileRunIsCurrent(onSettled, runIsCurrent) }),
    mutationFn: async (variables, context) => {
      const note = noteRun(queryClient, prefix);
      if (!current(note)) {
        throw new AdminAreaLeftError();
      }
      return mutationFn(variables, { ...context, api: adminApi(context.api, area, () => current(note)) });
    },
  });
  const { mutate: appMutate, mutateAsync: appMutateAsync } = result;
  type Rest = Parameters<typeof appMutate>;

  const mutate = useCallback(
    (...args: Rest) => {
      const note = noteRun(queryClient, prefix);
      appMutate(...guardArguments(args, () => isRunCurrent(queryClient, note, shown())));
    },
    [appMutate, prefix, queryClient, shown],
  );
  const mutateAsync = useCallback(
    async (...args: Rest) => {
      const note = noteRun(queryClient, prefix);
      const isCurrent = () => isRunCurrent(queryClient, note, shown());
      try {
        const data = await appMutateAsync(...guardArguments(args, isCurrent));
        if (!isCurrent()) throw new AdminAreaLeftError();
        return data;
      } catch (error) {
        if (!isCurrent()) throw new AdminAreaLeftError();
        throw error;
      }
    },
    [appMutateAsync, prefix, queryClient, shown],
  );
  return { ...result, mutate, mutateAsync };
}
