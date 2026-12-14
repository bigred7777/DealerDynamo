import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode, type SubmitEvent } from "react";
import { useForm, useWatch, type Control, type FieldErrors, type UseFormRegister } from "react-hook-form";
import { z } from "zod";
import { toApiError, type ApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { useAppMutation } from "../../api/useAppMutation";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Dialog, Field, maxReasonLength, TextArea, TextInput, useToast } from "../../ui";
import { emailProblem, nameProblem, serverTrim } from "../admin/people/personRules";
import {
  dialogWords,
  doneWords,
  leftWords,
  reasonFieldWords,
  refusalOf,
  refusalWords,
  type DealerPerson,
  type InviteField,
  type PeopleNotice,
  type PeopleWrite,
} from "./peopleAccessWords";
import styles from "./PeopleAndAccess.module.css";
import { reasonMessages } from "./statusChanges";
import { dealerKey } from "./useDealer";
import { dealerPeopleKey } from "./useDealerPeople";

/** What a people write answered: its data, or a refusal with the `Retry-After` of a 429 in whole seconds. No answer is thrown. */
type Answer<T> = { ok: true; data: T } | { ok: false; error: ApiError; retryAfterSeconds: number | undefined };

function refusedAnswer(response: Response, body: unknown): { ok: false; error: ApiError; retryAfterSeconds: number | undefined } {
  const header = response.headers.get("Retry-After")?.trim() ?? "";
  return { ok: false, error: toApiError(response, body), retryAfterSeconds: /^\d+$/.test(header) ? Number(header) : undefined };
}

/** How a dialog hands its result to the section (only while the section is still on the page). */
export interface PeopleDialogEvents {
  /** Cancel, Close or Escape (never while sending). */
  onClose: () => void;
  /** Done, or refused because the list was out of date: the dialog closes and the section says `notice`. */
  onNotice: (notice: PeopleNotice) => void;
  /** Refused because the dealer is Closed: the dialog closes (the toast is already shown, the dealer is being read again). */
  onDealerClosed: () => void;
}

interface Problem {
  id: number;
  lines: string[];
}

const reasonSchema = z.string().trim().min(1, { error: reasonMessages.missing }).max(maxReasonLength, { error: reasonMessages.tooLong });

/** True while the component is on the page: a write that ends after it is gone reports through a toast. */
function useMounted() {
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  return mounted;
}

/** The refusal Banner inside a dialog: its first line the title, the rest below. It takes focus when no field does. */
function ProblemBanner({ problem, focus }: { problem: Problem | undefined; focus: boolean }) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (problem !== undefined && focus) ref.current?.focus();
  }, [problem, focus]);
  if (problem === undefined) return null;
  return (
    <div ref={ref} tabIndex={-1} className={styles.dialogBanner}>
      <Banner key={problem.id} tone="bad" title={problem.lines[0] ?? ""}>
        {problem.lines.slice(1).map((line, index) => (
          <p key={`${String(index)}-${line}`} className={styles.line}>
            {line}
          </p>
        ))}
      </Banner>
    </div>
  );
}

/** The Reason field every staff people write asks for, with its count, always shown and tied to the field (as the status dialog's). */
function ReasonField<T extends { reason: string }>({
  register,
  control,
  errors,
}: {
  register: UseFormRegister<T>;
  control: Control<T>;
  errors: FieldErrors<T>;
}) {
  // The forms' value types all hold `reason: string`; react-hook-form's path types cannot see that through the generic.
  const name = "reason" as Parameters<UseFormRegister<T>>[0];
  const typed = useWatch({ control, name }) as string;
  const message = (errors as FieldErrors<{ reason: string }>).reason?.message;
  const countId = useId();
  return (
    <>
      <Field label={reasonFieldWords.label} required help={reasonFieldWords.help} error={message}>
        <TextArea aria-describedby={countId} {...register(name)} />
      </Field>
      <CharacterCount value={typed} max={maxReasonLength} id={countId} always />
    </>
  );
}

/**
 * The shared handling of one staff people write's result, for `write` about `name`. Success: the list is read again and `done(data)`
 * is said (in the section, or by a toast once the page was left). Refused: see `refusalOf`; the list is read again for a refusal that
 * says it is out of date and for an unconfirmed write, the dealer for a Closed one.
 */
function usePeopleResult(tenantId: string, dealerName: string, events: PeopleDialogEvents) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const mounted = useMounted();
  const readPeopleAgain = () => {
    void queryClient.invalidateQueries({ queryKey: dealerPeopleKey(tenantId) });
  };

  const succeeded = (notice: PeopleNotice) => {
    readPeopleAgain();
    if (mounted.current) events.onNotice(notice);
    // A warning's lines say what to do about it ("Let them know another way ..."): the toast keeps them.
    else if (notice.tone === "warn") toast.show([notice.title, ...notice.lines].join(" "), { tone: "warn" });
    else toast.show(notice.title, { tone: "neutral" });
  };

  /** Returns the refusal for the dialog to show, or undefined when it is dealt with (closed, stale, left, signed out). */
  const failed = (write: PeopleWrite, name: string, error: unknown, retryAfterSeconds?: number) => {
    if (isSessionEnded(error)) return undefined;
    const refusal = refusalOf(write, error, name, retryAfterSeconds);
    if (refusal === undefined) return undefined;
    if (refusal.kind === "closed") {
      void queryClient.invalidateQueries({ queryKey: dealerKey(tenantId), exact: true });
      readPeopleAgain();
      toast.show(refusalWords.closed(dealerName), { tone: "bad" });
      if (mounted.current) events.onDealerClosed();
      return undefined;
    }
    if (refusal.kind === "stale" || refusal.kind === "unconfirmed") readPeopleAgain();
    if (!mounted.current) {
      toast.show(refusal.kind === "unconfirmed" ? leftWords.unconfirmed(write, name) : leftWords.refused(write, name), { tone: "bad" });
      return undefined;
    }
    if (refusal.kind === "stale") {
      events.onNotice(refusal.notice);
      return undefined;
    }
    return refusal;
  };

  return { succeeded, failed, mounted };
}

/** The dialog frame the three writes share: title, description, the refusal Banner, the form and Cancel beside the confirming button. */
function ReasonDialogFrame({
  title,
  description,
  confirm,
  danger,
  busy,
  problem,
  problemFocus,
  formId,
  onClose,
  onSubmit,
  returnFocusTo,
  children,
}: {
  title: string;
  description: string;
  confirm: string;
  danger: boolean;
  busy: boolean;
  problem: Problem | undefined;
  problemFocus: boolean;
  formId: string;
  onClose: () => void;
  onSubmit: (event: SubmitEvent<HTMLFormElement>) => void;
  returnFocusTo: (() => HTMLElement | null | undefined) | undefined;
  children: ReactNode;
}) {
  return (
    <Dialog
      title={title}
      description={description}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            {dialogWords.cancel}
          </Button>
          <Button type="submit" form={formId} variant={danger ? "danger" : "primary"} busy={busy}>
            {confirm}
          </Button>
        </>
      }
    >
      <ProblemBanner problem={problem} focus={problemFocus} />
      <form id={formId} noValidate className={styles.form} onSubmit={onSubmit}>
        {children}
      </form>
    </Dialog>
  );
}

const reasonOnly = z.object({ reason: reasonSchema });
type ReasonValues = z.input<typeof reasonOnly>;

export interface PersonActionDialogProps extends PeopleDialogEvents {
  tenantId: string;
  dealerName: string;
  person: DealerPerson;
  /** "make": Make administrator (`makeTenantAdministrator`); "reset": Reset two-factor (`resetTenantPersonTwoFactor`). */
  action: "make" | "reset";
  returnFocusTo: () => HTMLElement | null | undefined;
}

/**
 * "Make {Name} an administrator?" or "Reset {Name}'s two-factor?": what happens, a required reason, Cancel and the action. Sent once
 * (single flight; busy while sending). The reason is free text: the mutation keeps nothing once finished (`gcTime: 0`).
 */
export function PersonActionDialog({ tenantId, dealerName, person, action, returnFocusTo, ...events }: PersonActionDialogProps) {
  const runOnce = useSingleFlight();
  const formId = useId();
  const name = person.displayName;
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const [problemFocus, setProblemFocus] = useState(true);
  const result = usePeopleResult(tenantId, dealerName, events);
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<ReasonValues>({ resolver: zodResolver(reasonOnly), defaultValues: { reason: "" }, shouldFocusError: true });

  const write = useAppMutation({
    gcTime: 0, // the reason is free text
    mutationFn: async (reason: string, { api }): Promise<Answer<{ noticeSent: boolean; alreadyAdministrator: boolean }>> => {
      const params = { path: { tenantId, userId: person.userId } };
      if (action === "make") {
        const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/people/{userId}/administrator", { params, body: { reason } });
        return data === undefined || !response.ok ? refusedAnswer(response, error) : { ok: true, data };
      }
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/people/{userId}/two-factor-reset", { params, body: { reason } });
      return data === undefined || !response.ok ? refusedAnswer(response, error) : { ok: true, data: { ...data, alreadyAdministrator: false } };
    },
  });
  const busy = isSubmitting || write.isPending;

  const said = (data: { noticeSent: boolean; alreadyAdministrator: boolean }): PeopleNotice => {
    if (action === "reset") return data.noticeSent ? doneWords.reset(name, person.state === "Active") : doneWords.resetNotTold(name);
    if (data.alreadyAdministrator) return doneWords.alreadyAdministrator(name);
    return data.noticeSent ? doneWords.made(name) : doneWords.madeNotTold(name);
  };

  const onSubmit = async (values: ReasonValues) => {
    await runOnce(async () => {
      let answer: Answer<{ noticeSent: boolean; alreadyAdministrator: boolean }>;
      try {
        answer = await write.mutateAsync(values.reason.trim());
      } catch (error) {
        const refusal = result.failed(action, name, error);
        if (refusal !== undefined) {
          setProblemFocus(true);
          setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines: refusal.lines }));
        }
        return;
      }
      if (answer.ok) {
        result.succeeded(said(answer.data));
        return;
      }
      const refusal = result.failed(action, name, answer.error, answer.retryAfterSeconds);
      if (refusal === undefined) return;
      const reasonRefused = refusal.kind === "fields" && refusal.fields.reason !== undefined;
      if (refusal.kind === "fields" && refusal.fields.reason !== undefined) {
        setError("reason", { type: "server", message: refusal.fields.reason });
        setFocus("reason");
      }
      setProblemFocus(!reasonRefused);
      setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines: refusal.lines }));
    });
  };

  return (
    <ReasonDialogFrame
      title={action === "make" ? dialogWords.makeTitle(name) : dialogWords.resetTitle(name)}
      description={action === "make" ? dialogWords.makeDescription(dealerName) : dialogWords.resetDescription}
      confirm={action === "make" ? dialogWords.makeConfirm : dialogWords.resetConfirm}
      danger={action === "reset"}
      busy={busy}
      problem={problem}
      problemFocus={problemFocus}
      formId={formId}
      onClose={events.onClose}
      returnFocusTo={returnFocusTo}
      onSubmit={(event) => {
        setProblem(undefined);
        void handleSubmit(onSubmit)(event);
      }}
    >
      <ReasonField register={register} control={control} errors={errors} />
    </ReasonDialogFrame>
  );
}

const inviteSchema = z.object({
  displayName: z.string().superRefine((value, context) => {
    const problem = nameProblem(value);
    if (problem !== undefined) context.addIssue({ code: "custom", message: problem });
  }),
  email: z.string().superRefine((value, context) => {
    const problem = emailProblem(value);
    if (problem !== undefined) context.addIssue({ code: "custom", message: problem });
  }),
  reason: reasonSchema,
});
type InviteValues = z.input<typeof inviteSchema>;
/** The fields in the order the form shows them (focus goes to the first one in error). */
const inviteFields: readonly InviteField[] = ["displayName", "email", "reason"];

export interface InviteAdministratorDialogProps extends PeopleDialogEvents {
  tenantId: string;
  dealerName: string;
  returnFocusTo: () => HTMLElement | null | undefined;
}

/**
 * "Invite an administrator": a name and an address, checked with the dealer's own invite rules (`personRules`, the server's), and a
 * required reason. The new person is Invited with Administrator at every store and a 7-day link (`inviteTenantAdministrator`). The
 * mutation keeps nothing once finished (`gcTime: 0`): it holds the address and the reason.
 */
export function InviteAdministratorDialog({ tenantId, dealerName, returnFocusTo, ...events }: InviteAdministratorDialogProps) {
  const runOnce = useSingleFlight();
  const formId = useId();
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const [problemFocus, setProblemFocus] = useState(true);
  const result = usePeopleResult(tenantId, dealerName, events);
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<InviteValues>({
    resolver: zodResolver(inviteSchema),
    defaultValues: { displayName: "", email: "", reason: "" },
    shouldFocusError: true,
  });

  const invite = useAppMutation({
    gcTime: 0, // the address and the reason
    mutationFn: async (body: { displayName: string; email: string; reason: string }, { api }) => {
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/administrators", { params: { path: { tenantId } }, body });
      return data === undefined || !response.ok ? refusedAnswer(response, error) : ({ ok: true, data } as const);
    },
  });
  const busy = isSubmitting || invite.isPending;

  const onSubmit = async (values: InviteValues) => {
    const name = serverTrim(values.displayName);
    await runOnce(async () => {
      let answer: Awaited<ReturnType<typeof invite.mutateAsync>>;
      try {
        answer = await invite.mutateAsync({ displayName: name, email: serverTrim(values.email), reason: values.reason.trim() });
      } catch (error) {
        const refusal = result.failed("invite", name, error);
        if (refusal !== undefined) {
          setProblemFocus(true);
          setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines: refusal.lines }));
        }
        return;
      }
      if (answer.ok) {
        result.succeeded(answer.data.invitationSent ? doneWords.invited(name) : doneWords.invitedNotSent(name));
        return;
      }
      const refusal = result.failed("invite", name, answer.error, answer.retryAfterSeconds);
      if (refusal === undefined) return;
      let fieldFocused = false;
      if (refusal.kind === "fields") {
        for (const field of inviteFields) {
          const message = refusal.fields[field];
          if (message !== undefined) setError(field, { type: "server", message });
        }
        const first = inviteFields.find((field) => refusal.fields[field] !== undefined);
        if (first !== undefined) {
          setFocus(first);
          fieldFocused = true;
        }
      }
      setProblemFocus(!fieldFocused);
      setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines: refusal.lines }));
    });
  };

  return (
    <ReasonDialogFrame
      title={dialogWords.inviteTitle}
      description={dialogWords.inviteDescription(dealerName)}
      confirm={dialogWords.inviteConfirm}
      danger={false}
      busy={busy}
      problem={problem}
      problemFocus={problemFocus}
      formId={formId}
      onClose={events.onClose}
      returnFocusTo={returnFocusTo}
      onSubmit={(event) => {
        setProblem(undefined);
        void handleSubmit(onSubmit)(event);
      }}
    >
      <Field label={dialogWords.nameLabel} required help={dialogWords.nameHelp} error={errors.displayName?.message}>
        <TextInput autoComplete="off" {...register("displayName")} />
      </Field>
      <Field label={dialogWords.emailLabel} required help={dialogWords.emailHelp} error={errors.email?.message}>
        <TextInput type="email" autoComplete="off" spellCheck={false} {...register("email")} />
      </Field>
      <ReasonField register={register} control={control} errors={errors} />
    </ReasonDialogFrame>
  );
}
