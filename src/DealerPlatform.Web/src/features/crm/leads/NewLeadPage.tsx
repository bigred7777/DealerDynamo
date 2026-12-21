import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { useForm, useWatch, type UseFormRegisterReturn } from "react-hook-form";
import { Link, useNavigate } from "react-router";
import { ApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Checkbox, ErrorState, Field, Select, Spinner, TextArea, TextInput, useToast } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage, isUnclearOutcome } from "../crmProblems";
import { formatStoreDateTime, isKnownZone, storeToday } from "../crmTime";
import type { MeRooftop } from "../crmTypes";
import { customerWords } from "../customers/customerWords";
import { useLeadSources, useNewestLeads } from "./leadQueries";
import { leadWords } from "./leadWords";
import { useCreateLead } from "./leadWrites";
import {
  defaultNewLeadValues,
  knownSource,
  newLeadCategories,
  newLeadLimits,
  newLeadProblems,
  newLeadRequest,
  newLeadSchema,
  newLeadTypes,
  type NewLeadField,
  type NewLeadValues,
} from "./newLeadForm";
import styles from "./LeadsPage.module.css";

const words = leadWords.newLead;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
/** The form's fields in their order on screen: a server refusal focuses the first one it names. */
const fieldOrder: readonly NewLeadField[] = [
  "store",
  "sourceName",
  "category",
  "type",
  "firstName",
  "lastName",
  "email",
  "phone",
  "year",
  "make",
  "model",
  "tradeIn",
  "comments",
  "textShown",
];

interface Problem {
  id: number;
  title: string;
  lines: string[];
  focus: boolean;
}

/** A native radio with its label (the consent's channel). */
function Radio({ label, registration, value }: { label: string; registration: UseFormRegisterReturn; value: string }) {
  return (
    <label className={styles.radio}>
      <input type="radio" value={value} {...registration} />
      {label}
    </label>
  );
}

/**
 * After a save whose outcome is unclear: the store's newest leads, read again now, so the person can see whether the first save made
 * the lead before saving again (the server has no idempotency key: a second save makes another). Rows name the customer (linked by the
 * lead's id only), the source and the day and time on the store's clock.
 */
function RecentLeadsCheck({ store, attempt, zone }: { store: MeRooftop; attempt: number; zone: string }) {
  const headingId = useId();
  const recent = useNewestLeads(store.rooftopId, attempt);
  let body;
  if (recent.data === undefined) {
    body = recent.isError ? (
      <ErrorState title={words.recentFailed} detail={crmErrorMessage(recent.error)} onRetry={() => void recent.refetch()} headingLevel={3} />
    ) : (
      <Spinner label={words.recentLoading} showLabel />
    );
  } else if (recent.data.items.length === 0) {
    body = <p className={styles.note}>{words.recentNone(store.name)}</p>;
  } else {
    body = (
      <ul className={styles.checkList}>
        {recent.data.items.map((row) => (
          <li key={row.id} className={styles.checkRow}>
            <Link to={paths.crm.lead(row.id)} className={styles.wrap}>
              {row.customerDisplayName === null || row.customerDisplayName.trim() === "" ? customerWords.noName : row.customerDisplayName}
            </Link>
            <span className={styles.wrap}>{row.leadSourceName}</span>
            <span>{formatStoreDateTime(row.receivedAt, zone)}</span>
          </li>
        ))}
      </ul>
    );
  }
  return (
    <section aria-labelledby={headingId} className={styles.check}>
      <h2 id={headingId} className={styles.checkHeading}>
        {words.recent(store.name)}
      </h2>
      {body}
    </section>
  );
}

/**
 * New lead (design 5.2 screen 4, `/crm/leads/new`, admitted by `lead.write` at any store): a phone or walk-in lead entered by hand, at
 * a store where the person holds `lead.write` (the selected store first when it allows it). Source (the dealership's names suggested;
 * a known one fixes its category), category, type, the customer (an email address or a phone number; the server reuses a customer
 * whose email or phone matches), an optional vehicle (year, make, model: what the lead keeps), trade-in, comments, and the customer's
 * agreement to texts or email at the number or address given (never a way around an earlier "asked to stop": the server keeps that).
 *
 * One save at a time. Created or marked a duplicate: the lead's page, in place of the form, with a toast (the page reads the lead and
 * shows who has it; a person without `lead.read` at the store stays here with an empty form). An unclear outcome (no answer, or a 5xx
 * but the API's own "unavailable"): "We could not tell", with the store's newest leads to check before saving again. Everything typed
 * is customer data: it is sent in the body only, and stays in the form on every refusal.
 */
export function NewLeadPage() {
  const { me, store: selected, can, canAnywhere, now, viewerZone } = useCrmArea();
  const auth = useAuth();
  const navigate = useNavigate();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const create = useCreateLead();
  const sourcesRead = useLeadSources(canAnywhere("lead.read"));
  const sources = useMemo(() => sourcesRead.data ?? [], [sourcesRead.data]);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  // After an unclear outcome: where to show the newest leads, and which attempt they follow (each unclear outcome reads them afresh).
  const [check, setCheck] = useState<{ store: MeRooftop; attempt: number } | undefined>(undefined);
  const bannerRef = useRef<HTMLDivElement>(null);
  const pageRef = useRef<HTMLDivElement>(null);
  const mounted = useRef(true);
  const formId = useId();
  const listId = useId();
  const channelHelpId = useId();
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  // The stores where the person may add leads: the selected one first (when it allows it), then by name.
  const writable = me.rooftops.filter((s) => s.permissions.includes("lead.write")).sort((a, b) => a.name.localeCompare(b.name));
  const stores = [...writable.filter((s) => same(s.rooftopId, selected.rooftopId)), ...writable.filter((s) => !same(s.rooftopId, selected.rooftopId))];
  const firstStore = stores[0];
  const zoneOf = (s: MeRooftop) => (isKnownZone(s.timeZone) ? s.timeZone : viewerZone);
  const maxYear = Number(storeToday(now(), firstStore === undefined ? viewerZone : zoneOf(firstStore)).slice(0, 4)) + 1;
  const schema = useMemo(() => newLeadSchema(maxYear), [maxYear]);

  const {
    register,
    control,
    handleSubmit,
    setError,
    setFocus,
    setValue,
    reset,
    formState: { errors },
  } = useForm<NewLeadValues>({ resolver: zodResolver(schema), defaultValues: defaultNewLeadValues(firstStore?.rooftopId ?? "") });

  const chosenStore = useWatch({ control, name: "store" });
  const sourceName = useWatch({ control, name: "sourceName" });
  const consent = useWatch({ control, name: "consent" });
  const channel = useWatch({ control, name: "consentChannel" });
  const comments = useWatch({ control, name: "comments" });
  const tradeIn = useWatch({ control, name: "tradeIn" });
  const textShown = useWatch({ control, name: "textShown" });
  const known = knownSource(sourceName, sources);
  // A store taken away (a refusal read `/api/me` again): the form must not keep sending it.
  const storeIds = stores.map((s) => s.rooftopId).join(",");
  useEffect(() => {
    if (!storeIds.split(",").some((id) => id !== "" && same(id, chosenStore))) setValue("store", storeIds.split(",")[0] ?? "");
  }, [storeIds, chosenStore, setValue]);
  const storeOf = (id: string) => stores.find((s) => same(s.rooftopId, id)) ?? me.rooftops.find((s) => same(s.rooftopId, id));

  const show = (title: string, lines: string[], focus = true) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, title, lines, focus }));
  };

  const onSubmit = (values: NewLeadValues) =>
    runOnce(async () => {
      setProblem(undefined);
      setCheck(undefined);
      const at = now();
      const store = storeOf(values.store);
      try {
        const answer = await create.mutateAsync(newLeadRequest(values, sources, at));
        create.reset();
        if (!mounted.current) return;
        toast.show(answer.outcome === "Duplicate" ? words.duplicate : words.created);
        if (can("lead.read", values.store)) {
          await navigate(paths.crm.lead(answer.leadId), { replace: true });
          return;
        }
        // The person cannot read leads there: the lead's page would be "not found". The form starts again for the next lead.
        reset(defaultNewLeadValues(values.store));
        pageRef.current?.querySelector("h1")?.focus();
      } catch (error) {
        create.reset();
        if (isSessionEnded(error) || !mounted.current) return;
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
          const found = newLeadProblems(error.fieldErrors, values);
          const lines: string[] = [];
          let first: NewLeadField | undefined;
          for (const item of found) {
            if ("field" in item) {
              setError(item.field, { type: "server", message: item.message });
              if (first === undefined || fieldOrder.indexOf(item.field) < fieldOrder.indexOf(first)) first = item.field;
            } else lines.push(item.line);
          }
          show(words.notCreated, lines.length > 0 ? lines : [words.correctFields], first === undefined);
          if (first !== undefined) setFocus(first);
          return;
        }
        if (error instanceof ApiError && (error.status === 403 || error.status === 404)) {
          // The person's permissions or stores may have changed: read who they are again, so the page and its choices follow.
          void auth.refresh();
          show(words.notCreated, [error.status === 403 ? words.forbidden : words.storeGone(store?.name ?? "")]);
          return;
        }
        if (isUnclearOutcome(error)) {
          // It may have been made, and saving again would make another: say so, and show the store's newest leads to check first.
          const canCheck = store !== undefined && can("lead.read", store.rooftopId);
          show(words.unclear.title, [canCheck ? words.unclear.next : words.unclear.nextNoList]);
          // Task 14 review m2: the store's newest leads, with no start time, so this browser's clock cannot hide the lead just made.
          if (canCheck) setCheck((current) => ({ store, attempt: (current?.attempt ?? 0) + 1 }));
          return;
        }
        show(words.notCreated, [crmErrorMessage(error)]);
      }
    });

  return (
    <div className={styles.page} ref={pageRef}>
      <CrmPageHeader title={words.title} showZoneLine={false} />
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} key={problem.id}>
          <Banner tone="bad" title={problem.title}>
            {problem.lines.map((line) => (
              <p key={line}>{line}</p>
            ))}
          </Banner>
        </div>
      )}
      {check !== undefined && <RecentLeadsCheck store={check.store} attempt={check.attempt} zone={zoneOf(check.store)} />}
      <form id={formId} aria-label={words.title} className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.leadSection}</legend>
          {stores.length > 1 ? (
            <Field label={words.store} help={words.storeHelp} required>
              <Select {...register("store")}>
                {stores.map((s) => (
                  <option key={s.rooftopId} value={s.rooftopId}>
                    {s.name}
                  </option>
                ))}
              </Select>
            </Field>
          ) : (
            <p className={styles.fixed}>
              {words.store}: {firstStore?.name}
            </p>
          )}
          <Field label={words.source} help={words.sourceHelp} error={errors.sourceName?.message} required>
            <TextInput list={listId} autoComplete="off" maxLength={200} {...register("sourceName")} />
          </Field>
          <datalist id={listId}>
            {sources.map((s) => (
              <option key={s.id} value={s.name} />
            ))}
          </datalist>
          {known === undefined ? (
            <Field label={words.category} required>
              <Select {...register("category")}>
                {newLeadCategories.map((c) => (
                  <option key={c} value={c}>
                    {words.categoryName[c]}
                  </option>
                ))}
              </Select>
            </Field>
          ) : (
            <p className={styles.fixed}>
              {words.category}: {words.categoryOfSource(words.categoryName[known.category])}
            </p>
          )}
          <Field label={words.type} required>
            <Select {...register("type")}>
              {newLeadTypes.map((t) => (
                <option key={t} value={t}>
                  {words.typeName[t]}
                </option>
              ))}
            </Select>
          </Field>
        </fieldset>

        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.customer}</legend>
          <p className={styles.help}>{words.customerHelp}</p>
          <div className={styles.pair}>
            <Field label={words.firstName} error={errors.firstName?.message}>
              <TextInput autoComplete="off" {...register("firstName")} />
            </Field>
            <Field label={words.lastName} error={errors.lastName?.message}>
              <TextInput autoComplete="off" {...register("lastName")} />
            </Field>
          </div>
          <div className={styles.pair}>
            <Field label={words.email} error={errors.email?.message}>
              <TextInput type="email" autoComplete="off" {...register("email")} />
            </Field>
            <Field label={words.phone} error={errors.phone?.message}>
              <TextInput type="tel" autoComplete="off" {...register("phone")} />
            </Field>
          </div>
        </fieldset>

        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.vehicle}</legend>
          <div className={styles.pair}>
            <div className={styles.year}>
              <Field label={words.year} error={errors.year?.message}>
                <TextInput inputMode="numeric" autoComplete="off" maxLength={4} {...register("year")} />
              </Field>
            </div>
            <Field label={words.make} error={errors.make?.message}>
              <TextInput autoComplete="off" {...register("make")} />
            </Field>
            <Field label={words.model} error={errors.model?.message}>
              <TextInput autoComplete="off" {...register("model")} />
            </Field>
          </div>
          <Field label={words.tradeIn} error={errors.tradeIn?.message}>
            <TextArea rows={2} {...register("tradeIn")} />
          </Field>
          <CharacterCount value={tradeIn} max={newLeadLimits.tradeIn} />
          <Field label={words.comments} help={words.commentsHelp} error={errors.comments?.message}>
            <TextArea rows={4} {...register("comments")} />
          </Field>
          <CharacterCount value={comments} max={newLeadLimits.comments} />
        </fieldset>

        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.consentTitle}</legend>
          <Checkbox label={words.consent} {...register("consent")} />
          {consent && (
            <>
              <fieldset className={styles.choices} aria-describedby={channelHelpId}>
                <legend className={styles.choicesLegend}>{words.channel}</legend>
                <Radio label={words.texts} value="Sms" registration={register("consentChannel")} />
                <Radio label={words.emails} value="Email" registration={register("consentChannel")} />
              </fieldset>
              <div id={channelHelpId}>
                <p className={styles.help}>{channel === "Sms" ? words.textsHelp : words.emailHelp}</p>
                <p className={styles.help}>{words.optOutStays}</p>
              </div>
              <Field label={words.textShown} help={words.textShownHelp} error={errors.textShown?.message} required>
                <TextArea rows={3} {...register("textShown")} />
              </Field>
              <CharacterCount value={textShown} max={newLeadLimits.textShown} />
            </>
          )}
        </fieldset>

        <div className={styles.actions}>
          <Button variant="primary" type="submit" busy={create.isPending}>
            {words.save}
          </Button>
          <Link to={paths.crm.leads} className={styles.cancelLink}>
            {words.cancel}
          </Link>
        </div>
      </form>
    </div>
  );
}
