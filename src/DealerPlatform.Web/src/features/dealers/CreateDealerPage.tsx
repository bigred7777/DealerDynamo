import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { Link, useNavigate } from "react-router";
import { ApiError, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { describeReason } from "../../api/reasonCodes";
import { useAppMutation } from "../../api/useAppMutation";
import { paths } from "../../app/paths";
import { usePageTitle } from "../../app/usePageTitle";
import { Banner, Button, Field, PageHeader, Select, TextInput } from "../../ui";
import {
  createDealerFields,
  createDealerSchema,
  dealerCodeMax,
  emailMax,
  mapServerErrors,
  nameMax,
  type CreateDealerValues,
} from "./createDealerForm";
import styles from "./CreateDealerPage.module.css";
import { inviteFailedState } from "./inviteState";
import { planOptions } from "./plans";
import { browserTimeZone as readBrowserTimeZone, defaultTimeZone, timeZoneOptions } from "./timeZones";

export interface CreateDealerPageProps {
  /** The browser's IANA zone, which picks the default time zone. Tests pass one; the app leaves it out and asks the browser. */
  browserTimeZone?: string | undefined;
}

/** A failed save, shown in the banner above the form. `id` remounts the banner, so the same words are announced again. */
interface SaveProblem {
  id: number;
  title: string;
  lines: string[];
  /** Move focus to the banner (when no field has an error to take it). */
  focus: boolean;
}

/**
 * Creating a dealer (`/dealers/new`): the dealer group, its first store, time zone and plan, and the first administrator, who is
 * sent an invitation. One form, checked with the server's own rules before sending.
 *
 * On success the dealer list queries are invalidated and the dealer's page opens; when the invitation email failed, the dealer page
 * is told so through router state (a flag and the administrator's user id) and offers to send it again. A refusal keeps everything
 * typed: field errors go on their fields (focus to the first), anything else to a banner (focus to the banner). A network failure or
 * server error may or may not have created the dealer, so the banner says nothing was confirmed and nothing is retried. The save
 * is sent once: the button is busy while it is under way, and a second submit (Enter in a field) is ignored.
 */
export function CreateDealerPage({ browserTimeZone }: CreateDealerPageProps) {
  usePageTitle("New dealer");
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [initialZone] = useState(() => defaultTimeZone(browserTimeZone ?? readBrowserTimeZone()) ?? "");
  const [problem, setProblem] = useState<SaveProblem | undefined>(undefined);
  const bannerRef = useRef<HTMLDivElement>(null);
  /** A save is under way: a second submit while it is (Enter in a field) does nothing. */
  const saving = useRef(false);

  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    formState: { errors, isSubmitting },
  } = useForm<CreateDealerValues>({
    resolver: zodResolver(createDealerSchema),
    defaultValues: {
      name: "",
      rooftopName: "",
      dealerCode: "",
      timeZone: initialZone,
      planCode: "",
      adminDisplayName: "",
      adminEmail: "",
    },
  });

  const create = useAppMutation({
    mutationFn: async (values: CreateDealerValues, { api }) => {
      const { data, error, response } = await api.POST("/ops/tenants", { body: values });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ["tenants", "list"] });
    },
  });

  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const showProblem = (title: string, lines: string[], focus: boolean) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, title, lines, focus }));
  };

  const showFailure = (error: unknown) => {
    if (!(error instanceof ApiError) || error.status >= 500) {
      // No answer, or the server failed part way: the dealer may or may not exist now.
      showProblem(
        "We could not confirm whether the dealer was created.",
        [
          "Check the dealer list before you try again, so the dealer is not created twice. What you typed is still here.",
          ...(error instanceof ApiError ? [error.message] : []),
        ],
        true,
      );
      return;
    }
    if (error.status === 401) {
      // The session has ended: the sign-in layer takes over.
      return;
    }
    const title = "The dealer was not created.";
    if (error.fieldErrors !== undefined) {
      const mapped = mapServerErrors(error.fieldErrors);
      const first = createDealerFields.find((field) => mapped.fields[field] !== undefined);
      for (const field of createDealerFields) {
        const message = mapped.fields[field];
        if (message !== undefined) setError(field, { type: "server", message });
      }
      showProblem(title, mapped.other.length > 0 ? mapped.other : ["Correct the fields marked with a problem, then try again."], first === undefined);
      if (first !== undefined) setFocus(first);
      return;
    }
    const lines = [error.detail ?? error.message];
    if (error.reasonCode !== undefined) {
      const reason = describeReason(error.reasonCode);
      lines.push(reason.title, reason.remedy);
    }
    showProblem(title, lines, true);
  };

  const onSubmit = async (values: CreateDealerValues) => {
    if (saving.current) return;
    saving.current = true;
    setProblem(undefined);
    try {
      const created = await create.mutateAsync(values);
      await navigate(paths.dealer(created.tenantId), created.inviteSent ? {} : { state: inviteFailedState(created.adminUserId) });
    } catch (error) {
      // A result after the session ended is not shown: the person is on their way to sign in.
      if (isSessionEnded(error)) return;
      showFailure(error);
    } finally {
      saving.current = false;
    }
  };

  return (
    <>
      <PageHeader title="New dealer" breadcrumb={[{ label: "Dealers", to: paths.dealers }, { label: "New dealer" }]} />
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.banner}>
          <Banner key={problem.id} tone="bad" title={problem.title}>
            {problem.lines.map((line, index) => (
              <p key={`${String(index)}-${line}`} className={styles.line}>
                {line}
              </p>
            ))}
          </Banner>
        </div>
      )}
      <p className={styles.intro}>
        Every field is required. The administrator gets an email inviting them to set up their sign-in.
      </p>
      <form className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
        <fieldset className={styles.section}>
          <legend className={styles.legend}>Dealer</legend>
          <Field
            label="Dealer group name"
            required
            help={`The name of the whole business, as staff will see it in the dealer list. Up to ${String(nameMax)} characters.`}
            error={errors.name?.message}
          >
            <TextInput autoComplete="off" {...register("name")} />
          </Field>
          <Field
            label="First store name"
            required
            help={`The group's first store (rooftop). Up to ${String(nameMax)} characters.`}
            error={errors.rooftopName?.message}
          >
            <TextInput autoComplete="off" {...register("rooftopName")} />
          </Field>
          <Field
            label="Dealer code"
            required
            help={`The first store's code. Up to ${String(dealerCodeMax)} characters. Letters, numbers, spaces and symbols are all allowed, and capital letters are kept as typed.`}
            error={errors.dealerCode?.message}
          >
            <TextInput autoComplete="off" spellCheck={false} className={styles.short} {...register("dealerCode")} />
          </Field>
          <Field
            label="Time zone"
            required
            help="The dealer's local time, used for things like when messages may be sent."
            error={errors.timeZone?.message}
          >
            <Select {...register("timeZone")}>
              <option value="">Choose a time zone</option>
              {timeZoneOptions.map((zone) => (
                <option key={zone.windowsId} value={zone.windowsId}>
                  {zone.label}
                </option>
              ))}
            </Select>
          </Field>
          <Field label="Plan" required help="Decides which parts of the platform the dealer can use." error={errors.planCode?.message}>
            <Select {...register("planCode")}>
              <option value="">Choose a plan</option>
              {planOptions.map((plan) => (
                <option key={plan.code} value={plan.code}>
                  {plan.label}
                </option>
              ))}
            </Select>
          </Field>
        </fieldset>
        <fieldset className={styles.section}>
          <legend className={styles.legend}>First administrator</legend>
          <Field
            label="Administrator's name"
            required
            help={`The person at the dealer who will set up their account. Up to ${String(nameMax)} characters.`}
            error={errors.adminDisplayName?.message}
          >
            <TextInput autoComplete="off" {...register("adminDisplayName")} />
          </Field>
          <Field
            label="Administrator's email address"
            required
            help={`The invitation is sent to this address. Up to ${String(emailMax)} characters.`}
            error={errors.adminEmail?.message}
          >
            <TextInput type="email" autoComplete="off" spellCheck={false} {...register("adminEmail")} />
          </Field>
        </fieldset>
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={isSubmitting || create.isPending}>
            Create dealer
          </Button>
          <Link to={paths.dealers}>Back to the dealer list</Link>
        </div>
      </form>
    </>
  );
}
