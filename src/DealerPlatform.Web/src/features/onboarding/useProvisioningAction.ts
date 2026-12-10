import { useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useCallback, useState } from "react";
import type { ApiClient } from "../../api/client";
import { ApiError, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { onboardingKey } from "./useOnboarding";

/**
 * How a provisioning action ended, for `ActionOutcome`:
 * - `done`: 200; `data` is what the server answered (the step as stored after the action).
 * - `unconfirmed`: no answer, or a 5xx without a reason code: it may or may not have happened.
 * - `busy`: another action of this dealer was running (409 `provisioning-busy`): someone else got there first.
 * - `stale`: 412 or 428 (an action that carried a version, such as business details sent with it).
 * - `forbidden`: 403.
 * - `refused`: any other refusal, with its code (a 502 or 503 with a code is a known answer, not "unconfirmed"), the step to finish
 *   first (`blockingStep`), and field errors for the caller's form.
 */
export type ActionOutcome<TData> =
  | { kind: "done"; data: TData | undefined }
  | { kind: "unconfirmed" }
  | { kind: "busy" }
  | { kind: "stale" }
  | { kind: "forbidden" }
  | { kind: "refused"; status: number; code: string | undefined; blockingStep: string | undefined; fieldErrors: Record<string, string[]> | undefined };

/** What `send` returns: an openapi-fetch result. */
export interface SendResult<TData> {
  data?: TData | undefined;
  error?: unknown;
  response: Response;
}

export interface ProvisioningActionOptions<TVariables, TData> {
  tenantId: string;
  /** Makes the one request, through the `api` it is handed. */
  send: (api: ApiClient, variables: TVariables) => Promise<SendResult<TData>>;
  /** More queries to re-read after the action (for example the connections after the Twilio account step). */
  alsoRefresh?: readonly QueryKey[] | undefined;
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
  return { kind: "refused", status: error.status, code, blockingStep: error.blockingStep, fieldErrors: error.fieldErrors };
}

/**
 * A provisioning action of the onboarding (`POST .../onboarding/sms/...`): no version check, so it is guarded instead. One run at a
 * time (`run` while one is going does nothing and resolves undefined), sent once (never retried), and whatever the result, the
 * onboarding (and `alsoRefresh`) is read again, because the server records failures on the step too. The variables are kept by
 * nothing once the run is over (`gcTime: 0`). `outcome` is the last run's result until `clear()` or the next run; `busy` is true while
 * the request is out. A run whose session ended resolves undefined and shows nothing.
 */
export function useProvisioningAction<TVariables, TData>({ tenantId, send, alsoRefresh = noKeys }: ProvisioningActionOptions<TVariables, TData>) {
  const queryClient = useQueryClient();
  const runOnce = useSingleFlight();
  const [outcome, setOutcome] = useState<ActionOutcome<TData> | undefined>(undefined);
  const mutation = useAppMutation({
    gcTime: 0,
    mutationFn: async (variables: TVariables, { api }) => {
      const { data, error, response } = await send(api, variables);
      if (!response.ok) throw toApiError(response, error);
      return data;
    },
  });
  const { mutateAsync } = mutation;

  const refresh = useCallback(() => {
    for (const key of [onboardingKey(tenantId), ...alsoRefresh]) void queryClient.invalidateQueries({ queryKey: key });
  }, [queryClient, tenantId, alsoRefresh]);

  const run = useCallback(
    async (variables: TVariables): Promise<ActionOutcome<TData> | undefined> => {
      let result: ActionOutcome<TData> | undefined;
      await runOnce(async () => {
        setOutcome(undefined);
        try {
          const data = await mutateAsync(variables);
          result = { kind: "done", data };
        } catch (error) {
          if (isSessionEnded(error)) return;
          result = classifyFailure(error);
        }
        setOutcome(result);
        refresh();
      });
      return result;
    },
    [runOnce, mutateAsync, refresh],
  );

  const clear = useCallback(() => {
    setOutcome(undefined);
  }, []);

  return { run, busy: mutation.isPending, outcome, clear };
}
