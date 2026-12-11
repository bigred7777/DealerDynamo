import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { Link, useNavigate } from "react-router";
import { ApiError, toApiError } from "../../api/problem";
import { readApi } from "../../api/client";
import { isSessionEnded } from "../../api/queryClient";
import { describeReason } from "../../api/reasonCodes";
import { useAppMutation } from "../../api/useAppMutation";
import { paths } from "../../app/paths";
import { usePageTitle } from "../../app/usePageTitle";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, Checkbox, Field, PageHeader, Select, TextInput, useToast } from "../../ui";
import {
  createDealerFields,
  createDealerSchema,
  dealerCodeMax,
  emailMax,
  mapServerErrors,
  nameMax,
  type CreateDealerValues,
} from "./createDealerForm";
import { createRefusalWords } from "./createDealerErrors";
import styles from "./CreateDealerPage.module.css";
import { defaultDealerListView, dealerListSearch } from "./dealerListParams";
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
  /** After an unconfirmed save: the dealer group name to look for in the dealer list (a business name, never personal data). */
  checkListFor?: string | undefined;
  /** The check before sending again found a dealer of this name: a link to it, and the tick that allows another one. */
  existing?: { id: string; name: string } | undefined;
}

/** How dealer names are compared before sending again: trimmed, case ignored. */
const sameName = (a: string, b: string) => a.trim().toLowerCase() === b.trim().toLowerCase();

/**
 * After a save that was not confirmed, whether a dealer of this name exists: "exists" (with the first such dealer), "absent", or
 * "unchecked" (the read failed or was cut short, so it cannot be told). Includes closed dealers.
 */
async function findDealerNamed(name: string): Promise<{ kind: "exists"; id: string; name: string } | { kind: "absent" } | { kind: "unchecked" }> {
  try {
    const { data, response } = await readApi.GET("/ops/tenants", { params: { query: { search: name.trim(), includeClosed: true, take: 100 } } });
    if (data === undefined || !response.ok) return { kind: "unchecked" };
    const match = data.items.find((t) => sameName(t.name, name));
    if (match !== undefined) return { kind: "exists", id: match.id, name: match.name };
    return data.total > data.items.length ? { kind: "unchecked" } : { kind: "absent" };
  } catch {
    return { kind: "unchecked" };
  }
}

const timeZoneHelpDefaulted =
  "Starts on your own time zone. Change it to the dealer's local time if it is different. It is used for things like when messages may be sent.";
const timeZoneHelpPlain = "The dealer's local time. It is used for things like when messages may be sent.";

/**
 * The toasts for a save that finished after the person left the page (the page cannot show it any more). They name the dealer
 * group (a business name, never personal data), so the person can find it in the list or tell engineering which one.
 */
function leftPageSuccess(name: string, inviteSent: boolean): string {
  return inviteSent
    ? `The dealer “${name}” was created.`
    : `The dealer “${name}” was created, but the invitation email could not be sent. Ask engineering to send it again.`;
}

function leftPageFailure(error: unknown, name: string): string {
  return error instanceof ApiError && error.status < 500
    ? `The dealer “${name}” was not created. Check the dealer list before you create it again.`
    : `We could not confirm whether the dealer “${name}” was created. Check the dealer list before you create it again.`;
}

/**
 * Creating a dealer (`/dealers/new`): the dealer group, its first store, time zone and plan, and the first administrator, who is
 * sent an invitation. One form, checked with the server's own rules before sending.
 *
 * On success the dealer list queries are invalidated and the dealer's page opens; when the invitation email failed, the dealer page
 * is told so through router state (a flag and the administrator's user id) and offers to send it again. A refusal keeps everything
 * typed: field errors go on their fields (focus to the first), anything else to a banner (focus to the banner). A network failure or
 * server error may or may not have created the dealer, so the banner says nothing was confirmed and nothing is retried; the next
 * press in this visit first looks for a dealer of that name (trimmed, case ignored, closed ones included) and sends nothing when one
 * exists (until "Create another dealer with this name" is ticked) or when the check fails or is cut short. The save
 * is sent once: the button is busy while it is under way, and a second submit (Enter in a field) is ignored. While it is under way
 * "Back to the dealer list" is inert; if the person leaves anyway (the menu), the result comes as a toast and nothing navigates.
 * The mutation keeps nothing in its cache once finished (`gcTime: 0`): its variables hold the administrator's name and email.
 */
export function CreateDealerPage({ browserTimeZone }: CreateDealerPageProps) {
  usePageTitle("New dealer");
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const savingNoteId = useId();
  /** Whether the page is still open: a save that finishes after the person left reports through a toast and does not navigate. */
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const [initialZone] = useState(() => defaultTimeZone(browserTimeZone ?? readBrowserTimeZone()) ?? "");
  const [problem, setProblem] = useState<SaveProblem | undefined>(undefined);
  const bannerRef = useRef<HTMLDivElement>(null);
  // The previous attempt in this visit was not confirmed (it may have created the dealer): the next one checks first.
  const unconfirmed = useRef(false);
  // The name the person ticked "Create another dealer with this name" for, after a check found one.
  const [anotherFor, setAnotherFor] = useState<string | undefined>(undefined);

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
    // The variables hold the administrator's name and email: keep nothing once the run is over.
    gcTime: 0,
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

  const showProblem = (title: string, lines: string[], focus: boolean, checkListFor?: string, existing?: { id: string; name: string }) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, title, lines, focus, checkListFor, existing }));
  };

  const showFailure = (error: unknown, values: CreateDealerValues) => {
    if (!(error instanceof ApiError) || error.status >= 500) {
      unconfirmed.current = true;
      void queryClient.invalidateQueries({ queryKey: ["tenants", "list"] });
      // No answer, or the server failed part way: the dealer may or may not exist now.
      showProblem(
        "We could not confirm whether the dealer was created.",
        [
          `What you typed is still here. Check the dealer list for “${values.name}” before you try again, so the dealer is not created twice.`,
        ],
        true,
        values.name,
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
    // The server's own sentences are never shown as written: a 400's detail goes through this endpoint's mapping.
    const lines = [error.status === 400 ? createRefusalWords(error.serverDetail) : error.message];
    if (error.reasonCode !== undefined) {
      const reason = describeReason(error.reasonCode);
      lines.push(reason.title, reason.remedy, `Code for support: ${error.reasonCode}`);
    }
    showProblem(title, lines, true);
  };

  /** After an unconfirmed attempt: whether to send now (nothing is sent when a dealer of the name exists, or that cannot be told). */
  const clearToSend = async (values: CreateDealerValues): Promise<boolean> => {
    if (!unconfirmed.current) return true;
    // Ticked for this name after a check found it: sent.
    if (anotherFor !== undefined && problem?.existing !== undefined && sameName(anotherFor, values.name) && sameName(problem.existing.name, values.name)) {
      return true;
    }
    const found = await findDealerNamed(values.name);
    if (!mounted.current) return false;
    if (found.kind === "absent") return true;
    setAnotherFor(undefined);
    if (found.kind === "exists") {
      showProblem(
        `A dealer named “${found.name}” already exists.`,
        [
          "Your earlier attempt may have created it. Nothing was sent this time.",
          "Open it to check. If you really need another dealer with this name, tick the box below and press Create dealer again.",
        ],
        true,
        undefined,
        { id: found.id, name: found.name },
      );
      return false;
    }
    showProblem(
      `We could not check whether a dealer named “${values.name.trim()}” already exists.`,
      ["Nothing was sent. Check the dealer list, or press Create dealer again to check again."],
      true,
      values.name,
    );
    return false;
  };

  const onSubmit = async (values: CreateDealerValues) => {
    await runOnce(async () => {
      if (!(await clearToSend(values))) return;
      setAnotherFor(undefined);
      try {
        const created = await create.mutateAsync(values);
        if (!mounted.current) {
          toast.show(leftPageSuccess(values.name, created.inviteSent), created.inviteSent ? {} : { tone: "warn" });
          return;
        }
        await navigate(
          paths.dealer(created.tenantId),
          created.inviteSent ? {} : { state: inviteFailedState(created.tenantId, created.adminUserId) },
        );
      } catch (error) {
        // A result after the session ended is not shown: the person is on their way to sign in.
        if (isSessionEnded(error)) return;
        if (!mounted.current) {
          toast.show(leftPageFailure(error, values.name), { tone: "bad" });
          return;
        }
        showFailure(error, values);
      }
    });
  };

  const busy = isSubmitting || create.isPending;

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
            {problem.checkListFor !== undefined && (
              <p className={styles.line}>
                <Link
                  to={paths.dealers + dealerListSearch({ ...defaultDealerListView, q: problem.checkListFor })}
                  target="_blank"
                  rel="noopener"
                >
                  Open the dealer list (opens in a new tab)
                </Link>
              </p>
            )}
            {problem.existing !== undefined && (
              <p className={styles.line}>
                <Link to={paths.dealer(problem.existing.id)} target="_blank" rel="noopener">
                  Open {problem.existing.name} (opens in a new tab)
                </Link>
              </p>
            )}
          </Banner>
          {/* Outside the alert, so ticking it is not read out with it. */}
          {problem.existing !== undefined && (
            <div className={styles.another}>
              <Checkbox
                label="Create another dealer with this name"
                checked={anotherFor !== undefined && sameName(anotherFor, problem.existing.name)}
                onChange={(event) => {
                  setAnotherFor(event.target.checked && problem.existing !== undefined ? problem.existing.name : undefined);
                }}
              />
            </div>
          )}
        </div>
      )}
      <p className={styles.intro}>
        Every field is required. The administrator gets an email inviting them to set up their sign-in.
      </p>
      <form
        className={styles.form}
        noValidate
        onSubmit={(event) => {
          // Every attempt starts clean, including one that then fails the form's own checks. A found dealer and its tick stay until
          // the attempt has decided (the tick is what lets it through).
          if (problem?.existing === undefined) setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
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
            help={initialZone === "" ? timeZoneHelpPlain : timeZoneHelpDefaulted}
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
          <Button type="submit" variant="primary" busy={busy}>
            Create dealer
          </Button>
          {busy ? (
            <>
              {/* Inert while saving: leaving would lose the result. Still focusable, and says why. */}
              <Link
                to={paths.dealers}
                aria-disabled="true"
                aria-describedby={savingNoteId}
                className={styles.inert}
                onClick={(event) => {
                  event.preventDefault();
                }}
              >
                Back to the dealer list
              </Link>
              <p id={savingNoteId} className={styles.savingNote}>
                Saving. Stay on this page until it finishes.
              </p>
            </>
          ) : (
            <Link to={paths.dealers}>Back to the dealer list</Link>
          )}
        </div>
      </form>
    </>
  );
}
