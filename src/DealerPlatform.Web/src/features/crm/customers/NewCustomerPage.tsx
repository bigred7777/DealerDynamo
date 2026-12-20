import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect, useId, useRef, useState } from "react";
import { useFieldArray, useForm, useWatch, type UseFormRegisterReturn } from "react-hook-form";
import { Link, useNavigate } from "react-router";
import { ApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Field, Select, TextInput } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmErrorMessage, isUnclearOutcome } from "../crmProblems";
import { contactLabels, newCustomerRequest, newCustomerSchema, serverProblems, type NewCustomerValues } from "./customerForm";
import { customerWords } from "./customerWords";
import { useCreateCustomer } from "./customerWrites";
import styles from "./customers.module.css";

const words = customerWords.create;

interface Problem {
  id: number;
  lines: string[];
  focus: boolean;
  /** The banner's title when it is not "not saved" (an unclear outcome). */
  title?: string | undefined;
}

/** A native radio with its label (the form's own groups: Type, and Primary in each email and phone row). */
function Radio({ label, registration, value }: { label: string; registration: UseFormRegisterReturn; value: string }) {
  return (
    <label className={styles.radio}>
      <input type="radio" value={value} {...registration} />
      {label}
    </label>
  );
}

/**
 * New customer (design 5.2 screen 7, `/crm/customers/new`, guarded by `customer.write` at some store): type, names or company, emails and
 * phones with labels and one primary of each, and the primary store (stores where the person may add customers; the selected store
 * first when it allows it). The server never matches a new customer to an existing one, so the page asks the person to search first.
 * Saved: the customer's page, in place of the form. Refused: the form stays as typed, with the server's field errors on their rows.
 */
export function NewCustomerPage() {
  const { me, store: selected } = useCrmArea();
  const auth = useAuth();
  const navigate = useNavigate();
  const runOnce = useSingleFlight();
  const create = useCreateCustomer();
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const bannerRef = useRef<HTMLDivElement>(null);
  const mounted = useRef(true);
  const formId = useId();
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    if (problem?.focus === true) bannerRef.current?.focus();
  }, [problem]);

  const stores = me.rooftops.filter((s) => s.permissions.includes("customer.write")).sort((a, b) => a.name.localeCompare(b.name));
  const defaultStore = stores.find((s) => s.rooftopId === selected.rooftopId) ?? stores[0];

  const {
    register,
    control,
    handleSubmit,
    setError,
    setFocus,
    setValue,
    getValues,
    formState: { errors },
  } = useForm<NewCustomerValues>({
    resolver: zodResolver(newCustomerSchema),
    defaultValues: {
      type: "Individual",
      firstName: "",
      lastName: "",
      companyName: "",
      emails: [{ address: "", label: "Other" }],
      primaryEmail: "0",
      phones: [{ number: "", label: "Mobile" }],
      primaryPhone: "0",
      store: defaultStore?.rooftopId ?? "",
    },
  });
  // A store taken away (a refusal read `/api/me` again): the form must not keep sending it. Back to the default, or nothing.
  const chosenStore = useWatch({ control, name: "store" });
  const storeIds = stores.map((s) => s.rooftopId).join(",");
  useEffect(() => {
    if (chosenStore !== "" && !storeIds.split(",").includes(chosenStore)) setValue("store", defaultStore?.rooftopId ?? "");
  }, [chosenStore, storeIds, defaultStore?.rooftopId, setValue]);
  const emails = useFieldArray({ control, name: "emails" });
  const phones = useFieldArray({ control, name: "phones" });
  const business = useWatch({ control, name: "type" }) === "Business";

  /** Removes row `index` of a list, keeping the primary on the same row (or the first, when the primary row goes). */
  const removeRow = (list: "emails" | "phones", index: number) => {
    const key = list === "emails" ? "primaryEmail" : "primaryPhone";
    const primary = Number(getValues(key));
    if (list === "emails") emails.remove(index);
    else phones.remove(index);
    setValue(key, String(primary === index ? 0 : primary > index ? primary - 1 : primary));
  };

  const show = (lines: string[], focus = true, title?: string) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, lines, focus, title }));
  };

  const onSubmit = (values: NewCustomerValues) =>
    runOnce(async () => {
      setProblem(undefined);
      const sent = newCustomerRequest(values);
      try {
        const id = await create.mutateAsync(sent.body);
        if (!mounted.current) return;
        await navigate(paths.crm.customer(id), { replace: true });
      } catch (error) {
        if (isSessionEnded(error) || !mounted.current) return;
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
          const found = serverProblems(error.fieldErrors, sent);
          const lines: string[] = [];
          let first: Parameters<typeof setFocus>[0] | undefined;
          for (const item of found) {
            if ("field" in item) {
              setError(item.field, { type: "server", message: item.message });
              first ??= item.field;
            } else if (!lines.includes(item.line)) lines.push(item.line);
          }
          show(lines.length > 0 ? lines : [words.correctFields], first === undefined);
          if (first !== undefined) setFocus(first);
          return;
        }
        if (error instanceof ApiError && (error.status === 403 || error.status === 404)) {
          // The person's permissions or stores may have changed: read who they are again, so the page and its choices follow.
          void auth.refresh();
          show([error.status === 403 ? words.forbidden : words.storeGone]);
          return;
        }
        if (error instanceof ApiError && error.status === 409) {
          show([words.conflict]);
          return;
        }
        // No answer, or any 5xx but the API's own "unavailable": it may have been made (Task 13 review I3). Nothing is read again (there
        // is no customer to read); the person is pointed to the search, as there is no duplicate check.
        if (isUnclearOutcome(error)) {
          show([words.unclear.next], true, words.unclear.title);
          return;
        }
        show([crmErrorMessage(error)]);
      }
    });

  return (
    <div className={styles.page}>
      <CrmPageHeader title={words.title} showZoneLine={false}>
        <p className={styles.subline}>
          <Link to={paths.crm.customers}>{words.searchFirst}</Link>
          {words.searchFirstRest}
        </p>
      </CrmPageHeader>
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} key={problem.id}>
          <Banner tone="bad" title={problem.title ?? words.notSaved}>
            {problem.lines.map((line) => (
              <p key={line}>{line}</p>
            ))}
          </Banner>
        </div>
      )}
      <form id={formId} className={styles.form} noValidate onSubmit={(event) => void handleSubmit(onSubmit)(event)}>
        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.type}</legend>
          <div className={styles.radios}>
            <Radio label={words.person} value="Individual" registration={register("type")} />
            <Radio label={words.business} value="Business" registration={register("type")} />
          </div>
          {business && (
            <Field label={words.companyName} required error={errors.companyName?.message}>
              <TextInput autoComplete="off" {...register("companyName")} />
            </Field>
          )}
          <Field label={business ? words.contactFirstName : words.firstName} error={errors.firstName?.message}>
            <TextInput autoComplete="off" {...register("firstName")} />
          </Field>
          <Field label={business ? words.contactLastName : words.lastName} error={errors.lastName?.message}>
            <TextInput autoComplete="off" {...register("lastName")} />
          </Field>
        </fieldset>

        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.emails}</legend>
          {emails.fields.map((row, index) => (
            <fieldset key={row.id} className={styles.pointRow}>
              <legend className={styles.rowLegend}>{words.emailRow(String(index + 1))}</legend>
              <div className={styles.pointValue}>
                <Field label={words.address} error={errors.emails?.[index]?.address?.message}>
                  <TextInput type="email" autoComplete="off" {...register(`emails.${String(index)}.address` as `emails.${number}.address`)} />
                </Field>
              </div>
              <div className={styles.pointLabel}>
                <Field label={words.label}>
                  <Select {...register(`emails.${String(index)}.label` as `emails.${number}.label`)}>
                    {contactLabels.map((label) => (
                      <option key={label} value={label}>
                        {customerWords.labels[label]}
                      </option>
                    ))}
                  </Select>
                </Field>
              </div>
              <Radio label={words.primary} value={String(index)} registration={register("primaryEmail")} />
              <Button
                variant="link"
                onClick={() => {
                  removeRow("emails", index);
                }}
              >
                {words.remove}
              </Button>
            </fieldset>
          ))}
          <div className={styles.actions}>
            <Button
              variant="secondary"
              onClick={() => {
                emails.append({ address: "", label: "Other" }, { shouldFocus: true });
              }}
            >
              {words.addEmail}
            </Button>
          </div>
        </fieldset>

        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.phones}</legend>
          {phones.fields.map((row, index) => (
            <fieldset key={row.id} className={styles.pointRow}>
              <legend className={styles.rowLegend}>{words.phoneRow(String(index + 1))}</legend>
              <div className={styles.pointValue}>
                <Field label={words.number} error={errors.phones?.[index]?.number?.message}>
                  <TextInput type="tel" autoComplete="off" {...register(`phones.${String(index)}.number` as `phones.${number}.number`)} />
                </Field>
              </div>
              <div className={styles.pointLabel}>
                <Field label={words.label}>
                  <Select {...register(`phones.${String(index)}.label` as `phones.${number}.label`)}>
                    {contactLabels.map((label) => (
                      <option key={label} value={label}>
                        {customerWords.labels[label]}
                      </option>
                    ))}
                  </Select>
                </Field>
              </div>
              <Radio label={words.primary} value={String(index)} registration={register("primaryPhone")} />
              <Button
                variant="link"
                onClick={() => {
                  removeRow("phones", index);
                }}
              >
                {words.remove}
              </Button>
            </fieldset>
          ))}
          <div className={styles.actions}>
            <Button
              variant="secondary"
              onClick={() => {
                phones.append({ number: "", label: "Mobile" }, { shouldFocus: true });
              }}
            >
              {words.addPhone}
            </Button>
          </div>
        </fieldset>

        <fieldset className={styles.fieldset}>
          <legend className={styles.legend}>{words.store}</legend>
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
            <p className={styles.note}>{defaultStore?.name}</p>
          )}
        </fieldset>

        <div className={styles.actions}>
          <Button variant="primary" type="submit" busy={create.isPending}>
            {words.save}
          </Button>
          <Link to={paths.crm.customers} className={styles.cancelLink}>
            {words.cancel}
          </Link>
        </div>
      </form>
    </div>
  );
}
