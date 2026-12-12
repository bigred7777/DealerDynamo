import { zodResolver } from "@hookform/resolvers/zod";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useForm, useWatch } from "react-hook-form";
import { ApiError, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { formatInstant } from "../../app/dates";
import { paths } from "../../app/paths";
import { usePageTitle } from "../../app/usePageTitle";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Dialog, Field, maxReasonLength, PageHeader, Spinner, TextArea } from "../../ui";
import { dealerKey } from "../dealers/useDealer";
import type { ViewAsClock } from "./clock";
import { mineOf, offsetOf, othersViewing, readSessionList, sessionFromList, sessionFromStart, sessionListKey, type SessionList } from "./sessionApi";
import type { ViewAsSession } from "./sessionStore";
import styles from "./StartViewAs.module.css";
import { startViewAsSchema, type StartViewAsValues } from "./startViewAsForm";
import { othersViewingLine, startTitle, viewingMeans } from "./viewAsWords";

/** The dealer to view, as the dealer list and the dealer's page know it. */
export interface ViewAsTenant {
  id: string;
  name: string;
  status: string;
}

export interface StartViewAsProps {
  tenant: ViewAsTenant;
  /** A dialog over the staff page (the dealer list, the dealer's page), or the page itself (a view address with nothing open). */
  frame: "dialog" | "page";
  clock: ViewAsClock;
  /** Cancel, Close or Escape. */
  onCancel: () => void;
  /** A session to view with, started here or one of the staff member's own carried on: the caller keeps it and opens the area. */
  onReady: (session: ViewAsSession) => void;
}

interface Problem {
  id: number;
  lines: string[];
}

const reasonHelp = "Why you are viewing as this dealer, for example the dealer asked for help with a setting. It is recorded with the view.";

/**
 * Starting a view as the dealer (`startImpersonation`), or carrying on with the staff member's own open view of that dealer.
 *
 * - On opening it reads the dealer's open sessions (a staff read, not audited). One of the staff member's own: "Carry on viewing"
 *   (no new reason; the list is read again on the press, and a view that has ended since gives the reason form with a line saying
 *   so) and "End it" (`endImpersonation`, then the reason form). Another staff member's: one neutral line, no names.
 * - Start: a reason of 1 to 500 characters with its count. One request per press (`useSingleFlight` and the busy button).
 * - No answer, or a 5xx: nothing is sent again. The list is read: a session of the staff member's own is offered with a line that the
 *   start may have gone through (never taken on by itself); none: it says nothing started. If that read fails, the next Start reads
 *   the list before anything is sent.
 * - 409 `tenant-closed`: said here, nothing more can be started, and the dealer is read again so the page behind turns read-only.
 */
export function StartViewAs({ tenant, frame, clock, onCancel, onReady }: StartViewAsProps) {
  const queryClient = useQueryClient();
  const runOnce = useSingleFlight();
  const formId = useId();
  const countId = useId();
  const problemRef = useRef<HTMLDivElement>(null);
  const listKey = sessionListKey(tenant.id);
  const list = useQuery({
    queryKey: listKey,
    queryFn: ({ signal }) => readSessionList(tenant.id, clock, signal),
    staleTime: 0,
    gcTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const [needsCheck, setNeedsCheck] = useState(false);
  const [mayHaveStarted, setMayHaveStarted] = useState(false);
  const [endedMine, setEndedMine] = useState(false);
  /** "Carry on viewing" is checking that the view is still open. */
  const [checkingMine, setCheckingMine] = useState(false);
  /** "Carry on viewing" found the view it offered no longer open. */
  const [mineGone, setMineGone] = useState(false);
  const [closed, setClosed] = useState(tenant.status === "Closed");
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const mine = mineOf(list.data);

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<StartViewAsValues>({ resolver: zodResolver(startViewAsSchema), defaultValues: { reason: "" } });
  const reasonTyped = useWatch({ control, name: "reason" });

  const start = useAppMutation({
    // The reason is free text: nothing of a finished run is kept.
    gcTime: 0,
    mutationFn: async (reason: string, { api }) => {
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/impersonation", { params: { path: { tenantId: tenant.id } }, body: { reason } });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return sessionFromStart(tenant.id, data, offsetOf(response, clock));
    },
  });
  const end = useAppMutation({
    gcTime: 0,
    mutationFn: async (sessionId: string, { api }) => {
      const { error, response } = await api.DELETE("/ops/tenants/{tenantId}/impersonation/{sessionId}", {
        params: { path: { tenantId: tenant.id, sessionId } },
      });
      // 404: already gone.
      if (!response.ok && response.status !== 404) throw toApiError(response, error);
    },
  });

  useEffect(() => {
    if (problem !== undefined) problemRef.current?.focus();
  }, [problem]);

  // A start that answers after this form has gone (the staff member left the page) opens nothing and is not kept: the session the
  // server opened is found by the list the next time (R9: never taken on by itself).
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  // After "End it" the buttons pressed are gone: the reason field takes focus.
  const [focusReason, setFocusReason] = useState(0);
  useEffect(() => {
    if (focusReason > 0) setFocus("reason");
  }, [focusReason, setFocus]);

  const show = (lines: string[]) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines }));
  };

  /** Reads the list again (into the same query); undefined when the read failed. */
  const check = async (): Promise<SessionList | undefined> => {
    try {
      return await queryClient.query({ queryKey: listKey, queryFn: () => readSessionList(tenant.id, clock), staleTime: 0, gcTime: 0 });
    } catch {
      return undefined;
    }
  };

  const failed = async (error: unknown) => {
    if (error instanceof ApiError && error.status < 500) {
      if (error.status === 401) return; // the sign-in layer takes over
      if (error.status === 400 && error.fieldErrors?.["reason"] !== undefined) {
        setError("reason", { type: "server", message: `Enter a reason of 1 to ${String(maxReasonLength)} characters.` });
        setFocus("reason");
        return;
      }
      if (reasonCodeOf(error) === "tenant-closed") {
        setClosed(true);
        void queryClient.invalidateQueries({ queryKey: dealerKey(tenant.id) });
        show([`${tenant.name} is Closed, so no one can view it as the dealer.`, "Closing cannot be undone. You can still look at its details on its page."]);
        return;
      }
      if (error.status === 404) {
        show(["Viewing did not start.", "This dealer no longer exists."]);
        return;
      }
      if (error.status === 403) {
        show(["Viewing did not start.", "You do not have access to view this dealer as the dealer. If you think you should, ask whoever manages staff accounts."]);
        return;
      }
      show(["Viewing did not start.", error.message]);
      return;
    }
    // No answer, or a server error: the start may have gone through. Nothing is sent again before the list says what is open.
    setNeedsCheck(true);
    const fresh = await check();
    if (fresh === undefined) {
      show(["We could not confirm whether viewing started.", "Try again: we will check for an open view of this dealer first."]);
      return;
    }
    setNeedsCheck(false);
    if (mineOf(fresh) !== undefined) {
      setMayHaveStarted(true);
      return;
    }
    show(["Viewing did not start.", "We could not confirm the start, and you have no open view of this dealer. You can try again."]);
  };

  const onSubmit = async ({ reason }: StartViewAsValues) => {
    await runOnce(async () => {
      if (closed) return;
      if (needsCheck || list.isError || list.isPending) {
        const fresh = await check();
        if (fresh === undefined) {
          setNeedsCheck(true);
          show(["We could not check whether you already have an open view of this dealer.", "Nothing was started. Try again."]);
          return;
        }
        setNeedsCheck(false);
        // One of the staff member's own is open: the choice to carry on shows instead.
        if (mineOf(fresh) !== undefined) return;
      }
      try {
        const session = await start.mutateAsync(reason);
        if (mounted.current) onReady(session);
      } catch (error) {
        if (isSessionEnded(error) || !mounted.current) return;
        await failed(error);
      }
    });
  };

  // The list was read when the form opened: the view may have ended since (its time ran out, or it was ended elsewhere). Read it
  // again on the press and carry on only with that same view, never another one.
  const carryOn = () => {
    if (mine === undefined) return;
    const sessionId = mine.sessionId;
    void runOnce(async () => {
      setProblem(undefined);
      setCheckingMine(true);
      const fresh = await check();
      if (!mounted.current) return;
      setCheckingMine(false);
      if (fresh === undefined) {
        show(["We could not check that your open view is still open.", "Try again."]);
        return;
      }
      const same = mineOf(fresh);
      if (same?.sessionId === sessionId) {
        onReady(sessionFromList(tenant.id, same, fresh.offsetMs));
        return;
      }
      setMayHaveStarted(false);
      setMineGone(true);
      setFocusReason((count) => count + 1);
    });
  };

  const endMine = () => {
    if (mine === undefined) return;
    const sessionId = mine.sessionId;
    void runOnce(async () => {
      setProblem(undefined);
      try {
        await end.mutateAsync(sessionId);
      } catch (error) {
        if (isSessionEnded(error) || (error instanceof ApiError && error.status === 401)) return;
        show(["We could not end your open view.", "Try again."]);
        return;
      }
      queryClient.setQueryData<SessionList>(listKey, (old) => (old === undefined ? old : { ...old, sessions: old.sessions.filter((s) => s.sessionId !== sessionId) }));
      setMayHaveStarted(false);
      setEndedMine(true);
      setFocusReason((count) => count + 1);
    });
  };

  const busy = isSubmitting || start.isPending || end.isPending;
  const choosing = mine !== undefined && !closed;
  const mineUntil = mine === undefined ? "" : formatInstant(Date.parse(mine.expiresAt) - (list.data?.offsetMs ?? 0));
  const title = startTitle(tenant.name);

  const body = (
    <div className={styles.body}>
      {problem !== undefined && (
        <div ref={problemRef} tabIndex={-1} className={styles.problem}>
          <Banner key={problem.id} tone="bad" title={problem.lines[0] ?? ""}>
            {problem.lines.slice(1).map((line) => (
              <p key={line} className={styles.line}>
                {line}
              </p>
            ))}
          </Banner>
        </div>
      )}
      <p className={styles.line}>{viewingMeans}</p>
      {othersViewing(list.data) && <p className={styles.line}>{othersViewingLine}</p>}
      {closed ? null : list.isPending ? (
        <Spinner label="Checking for an open view of this dealer" showLabel />
      ) : choosing ? (
        <>
          {mayHaveStarted && (
            <p className={styles.line}>Your start may have gone through: we could not confirm it, and you now have an open view of this dealer.</p>
          )}
          <p className={styles.line}>
            You already have an open view of {tenant.name}, until {mineUntil}. You can
            carry on with it, or end it and start a new one.
          </p>
        </>
      ) : (
        <>
          {list.isError && (
            <p className={styles.line}>We could not check whether you already have an open view of this dealer. Starting will check again first.</p>
          )}
          {endedMine && <p className={styles.line}>Your open view was ended. Give a reason to start a new one.</p>}
          {mineGone && !endedMine && <p className={styles.line}>Your earlier view has ended. Give a reason to start a new one.</p>}
          <form
            id={formId}
            noValidate
            className={styles.form}
            onSubmit={(event) => {
              setProblem(undefined);
              void handleSubmit(onSubmit)(event);
            }}
          >
            <Field label="Reason" required help={reasonHelp} error={errors.reason?.message}>
              <TextArea aria-describedby={countId} {...register("reason")} />
            </Field>
            <CharacterCount value={reasonTyped} max={maxReasonLength} id={countId} always />
          </form>
        </>
      )}
    </div>
  );

  const footer = (
    <>
      <Button variant="secondary" disabled={busy} onClick={onCancel}>
        Cancel
      </Button>
      {closed ? null : choosing ? (
        <>
          <Button variant="secondary" busy={end.isPending} disabled={start.isPending || checkingMine} onClick={endMine}>
            End it
          </Button>
          <Button variant="primary" busy={checkingMine} disabled={busy} onClick={carryOn}>
            Carry on viewing
          </Button>
        </>
      ) : (
        <Button type="submit" form={formId} variant="primary" busy={busy || list.isPending}>
          Start viewing
        </Button>
      )}
    </>
  );

  if (frame === "dialog") {
    return (
      <Dialog title={title} onClose={onCancel} busy={busy} footer={footer}>
        {body}
      </Dialog>
    );
  }
  return (
    <StartPage title={title} tenant={tenant}>
      {body}
      <div className={styles.actions}>{footer}</div>
    </StartPage>
  );
}

function StartPage({ title, tenant, children }: { title: string; tenant: ViewAsTenant; children: ReactNode }) {
  usePageTitle(title);
  return (
    <div className={styles.page}>
      <PageHeader title={title} breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label: tenant.name, to: paths.dealer(tenant.id) }, { label: "View as dealer admin" }]} />
      {children}
    </div>
  );
}
