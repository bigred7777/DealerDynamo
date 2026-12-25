import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog, Field, Select, TextInput } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome } from "../crmProblems";
import { useReadAgain } from "../readAgain";
import { companyMax, nameMax } from "./customerForm";
import { profilePatch, type ProfileValues } from "./customerProfilePatch";
import { etagOf, type CustomerRead, type CustomerRecord } from "./customerQueries";
import { customerWords } from "./customerWords";
import { useUpdateCustomer } from "./customerWrites";
import styles from "./customers.module.css";

const words = customerWords.profile;
const fieldWords = customerWords.fields;

type TextField = "firstName" | "lastName" | "companyName";
/** After a Reload: the line under each field both people changed, saying the colleague's value. */
type ChangedToo = Partial<Record<keyof ProfileValues, string>>;
type Errors = Partial<Record<TextField, string>>;

interface Refusal {
  title: string;
  line: string;
  /** Someone else changed the customer: Reload is offered. */
  stale: boolean;
}

function profileValuesOf(customer: CustomerRecord): ProfileValues {
  return {
    type: customer.type,
    firstName: customer.firstName ?? "",
    lastName: customer.lastName ?? "",
    companyName: customer.companyName ?? "",
    preferredContactMethod: customer.preferredContactMethod ?? "",
    lifecycleStage: customer.lifecycleStage,
    primaryRooftopId: customer.primaryRooftopId ?? "",
  };
}

function check(values: ProfileValues): Errors {
  const errors: Errors = {};
  const blank = (value: string) => value.trim() === "";
  if (values.type === "Business" && blank(values.companyName)) errors.companyName = fieldWords.companyRequired;
  if (values.type === "Individual" && blank(values.firstName) && blank(values.lastName)) errors.lastName = fieldWords.nameRequired;
  if (values.firstName.trim().length > nameMax) errors.firstName = fieldWords.atMost(String(nameMax));
  if (values.lastName.trim().length > nameMax) errors.lastName = fieldWords.atMost(String(nameMax));
  if (values.companyName.trim().length > companyMax) errors.companyName = fieldWords.atMost(String(companyMax));
  return errors;
}

/** The server's field errors (`PatchAsync`) in the dialog's words; undefined for a key the dialog has no field for. */
function serverError(key: string, message: string): [TextField, string] | undefined {
  if (key === "companyName") return [key, message.startsWith("A business") ? fieldWords.companyRequired : fieldWords.atMost(String(companyMax))];
  if (key === "lastName") return [key, message.startsWith("An individual") ? fieldWords.nameRequired : fieldWords.atMost(String(nameMax))];
  if (key === "firstName") return [key, fieldWords.atMost(String(nameMax))];
  return undefined;
}

/**
 * Edits the customer's profile (design 5.2 screen 6): type, names or company, preferred contact, stage and primary store. The preferred
 * language is shown on the page but not edited here (free text on the server, ruling Q10). The dialog keeps the ETag and the values it
 * opened with; Save sends only what the person changed (`profilePatch`) with If-Match. When someone else changed the customer meanwhile
 * (412) nothing is saved, what the person typed stays, and Reload reads the customer again: their change arrives in the fields the person
 * left alone, the person's own edits stay (a line under a field both changed says the colleague's value), and they save again. Never
 * retried by itself.
 */
export function ProfileDialog({ read, onReload, onClose }: { read: CustomerRead; onReload: () => void; onClose: () => void }) {
  const { me } = useCrmArea();
  const auth = useAuth();
  const queryClient = useQueryClient();
  const update = useUpdateCustomer();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const formId = useId();
  const [pinned, setPinned] = useState<{ etag: string; values: ProfileValues }>(() => ({ etag: etagOf(read), values: profileValuesOf(read.customer) }));
  const [values, setValues] = useState<ProfileValues>(pinned.values);
  // What the form holds now, for the Reload merge after its read.
  const valuesRef = useRef(values);
  useEffect(() => {
    valuesRef.current = values;
  }, [values]);
  // Final review B Minor 4: a field both people changed keeps the person's value, and says the colleague's under it.
  const [changedToo, setChangedToo] = useState<ChangedToo>({});
  const [errors, setErrors] = useState<Errors>({});
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [reloading, setReloading] = useState(false);
  const firstNameRef = useRef<HTMLInputElement>(null);
  const lastNameRef = useRef<HTMLInputElement>(null);
  const companyNameRef = useRef<HTMLInputElement>(null);
  const id = read.customer.id;

  const set = <K extends keyof ProfileValues>(key: K, value: ProfileValues[K]) => {
    setValues((current) => ({ ...current, [key]: value }));
  };

  /** A saved value as the field shows it, for the "someone else changed this" line. */
  const shownValue = (key: keyof ProfileValues, from: ProfileValues): string => {
    const value = from[key];
    if (value === "") return words.clearedToo;
    let shown: string = value;
    if (key === "type") shown = customerWords.type[from.type];
    else if (key === "preferredContactMethod") shown = from.preferredContactMethod === "" ? customerWords.contactChoice.none : customerWords.contactChoice[from.preferredContactMethod];
    else if (key === "lifecycleStage") shown = customerWords.stage[from.lifecycleStage];
    else if (key === "primaryRooftopId") shown = me.rooftops.find((r) => r.rooftopId.toLowerCase() === value.toLowerCase())?.name ?? words.otherStore;
    return words.changedToo(shown);
  };
  const lineFor = (key: keyof ProfileValues) => changedToo[key];

  const focusFirst = (found: Errors) => {
    const first = (["companyName", "firstName", "lastName"] as const).find((key) => found[key] !== undefined);
    const target = first === "companyName" ? companyNameRef : first === "firstName" ? firstNameRef : first === "lastName" ? lastNameRef : undefined;
    target?.current?.focus();
  };

  const reload = () =>
    runOnce(async () => {
      setReloading(true);
      try {
        await queryClient.invalidateQueries({ queryKey: crmKeys.customer(id) });
        const fresh = queryClient.getQueryData<CustomerRead>(crmKeys.customer(id));
        if (fresh === undefined) {
          onReload();
          return;
        }
        const now = profileValuesOf(fresh.customer);
        // Fields the person left alone take what is saved now; their own edits stay, and a line says what the colleague saved there.
        const typed = valuesRef.current;
        const merged = { ...now };
        const both: ChangedToo = {};
        for (const key of Object.keys(typed) as (keyof ProfileValues)[]) {
          if (typed[key] === pinned.values[key]) continue;
          Object.assign(merged, { [key]: typed[key] });
          if (now[key] !== pinned.values[key] && now[key] !== typed[key]) both[key] = shownValue(key, now);
        }
        setValues(merged);
        setChangedToo(both);
        setPinned({ etag: etagOf(fresh), values: now });
        setRefusal(undefined);
      } finally {
        setReloading(false);
      }
    });

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const found = check(values);
      setErrors(found);
      if (Object.keys(found).length > 0) {
        focusFirst(found);
        return;
      }
      const patch = profilePatch(pinned.values, values);
      if (Object.keys(patch).length === 0) {
        onClose();
        return;
      }
      setRefusal(undefined);
      try {
        await update.mutateAsync({ id, etag: pinned.etag, patch });
        onClose();
      } catch (error) {
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          setRefusal({ title: customerWords.header.stale, line: words.staleNext, stale: true });
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
          const server: Errors = {};
          for (const [key, messages] of Object.entries(error.fieldErrors)) {
            const mapped = serverError(key, messages.join(" "));
            if (mapped !== undefined) server[mapped[0]] = mapped[1];
          }
          setErrors(server);
          setRefusal({ title: words.notSaved, line: customerWords.create.correctFields, stale: false });
          focusFirst(server);
          return;
        }
        if (error instanceof ApiError && (error.status === 403 || (error.status === 404 && "primaryRooftopId" in patch))) {
          void auth.refresh();
          setRefusal({ title: words.notSaved, line: error.status === 403 ? customerWords.create.forbidden : words.storeGone, stale: false });
          return;
        }
        if (isUnclearOutcome(error)) {
          // It may have been saved (Task 13 review I3): read the customer again; what was typed stays, and Save compares with it.
          const answered = await again.record(crmKeys.customer(id));
          setRefusal({ title: words.unclear.title, line: answered ? words.unclear.next : words.unclear.notRead, stale: false });
          return;
        }
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error), stale: false });
      }
    });
  };

  const writable = me.rooftops.filter((s) => s.permissions.includes("customer.write")).sort((a, b) => a.name.localeCompare(b.name));
  const current = pinned.values.primaryRooftopId;
  const currentListed = current === "" || writable.some((s) => s.rooftopId.toLowerCase() === current.toLowerCase());
  const currentName = me.rooftops.find((s) => s.rooftopId.toLowerCase() === current.toLowerCase())?.name ?? words.otherStore;
  const saving = update.isPending || again.reading;
  const busy = saving || reloading;

  return (
    <Dialog
      title={words.edit}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.cancel}
          </Button>
          <Button variant="primary" type="submit" form={formId} busy={saving}>
            {words.save}
          </Button>
        </>
      }
    >
      <form id={formId} className={styles.dialogForm} noValidate onSubmit={submit}>
        {refusal !== undefined && (
          <Banner
            tone="bad"
            title={refusal.title}
            action={refusal.stale ? { label: customerWords.header.reload, onClick: () => void reload() } : undefined}
          >
            <p>{refusal.line}</p>
          </Banner>
        )}
        <fieldset className={styles.radios} aria-describedby={lineFor("type") === undefined ? undefined : `${formId}-type-changed`}>
          <legend className={styles.rowLegend}>{words.type}</legend>
          {(["Individual", "Business"] as const).map((type) => (
            <label key={type} className={styles.radio}>
              <input
                type="radio"
                name={`${formId}-type`}
                value={type}
                checked={values.type === type}
                onChange={() => {
                  set("type", type);
                }}
              />
              {customerWords.type[type]}
            </label>
          ))}
          {lineFor("type") !== undefined && (
            <p id={`${formId}-type-changed`} className={styles.muted}>
              {lineFor("type")}
            </p>
          )}
        </fieldset>
        <Field label={customerWords.create.firstName} error={errors.firstName} help={lineFor("firstName")}>
          <TextInput
            ref={firstNameRef}
            autoComplete="off"
            value={values.firstName}
            onChange={(event) => {
              set("firstName", event.target.value);
            }}
          />
        </Field>
        <Field label={customerWords.create.lastName} error={errors.lastName} help={lineFor("lastName")}>
          <TextInput
            ref={lastNameRef}
            autoComplete="off"
            value={values.lastName}
            onChange={(event) => {
              set("lastName", event.target.value);
            }}
          />
        </Field>
        <Field label={customerWords.create.companyName} required={values.type === "Business"} error={errors.companyName} help={lineFor("companyName")}>
          <TextInput
            ref={companyNameRef}
            autoComplete="off"
            value={values.companyName}
            onChange={(event) => {
              set("companyName", event.target.value);
            }}
          />
        </Field>
        <Field label={words.preferredContact} help={lineFor("preferredContactMethod")}>
          <Select
            value={values.preferredContactMethod}
            onChange={(event) => {
              set("preferredContactMethod", event.target.value as ProfileValues["preferredContactMethod"]);
            }}
          >
            <option value="">{customerWords.contactChoice.none}</option>
            <option value="Sms">{customerWords.contactChoice.Sms}</option>
            <option value="Email">{customerWords.contactChoice.Email}</option>
            <option value="Call">{customerWords.contactChoice.Call}</option>
          </Select>
        </Field>
        <Field label={words.stage} help={lineFor("lifecycleStage")}>
          <Select
            value={values.lifecycleStage}
            onChange={(event) => {
              set("lifecycleStage", event.target.value as ProfileValues["lifecycleStage"]);
            }}
          >
            {(["Prospect", "Customer", "Lost"] as const).map((stage) => (
              <option key={stage} value={stage}>
                {customerWords.stage[stage]}
              </option>
            ))}
          </Select>
        </Field>
        <Field label={words.primaryStore} help={lineFor("primaryRooftopId")}>
          <Select
            value={values.primaryRooftopId}
            onChange={(event) => {
              set("primaryRooftopId", event.target.value);
            }}
          >
            <option value="">{words.noPrimaryStore}</option>
            {writable.map((s) => (
              <option key={s.rooftopId} value={s.rooftopId}>
                {s.name}
              </option>
            ))}
            {!currentListed && <option value={current}>{currentName}</option>}
          </Select>
        </Field>
      </form>
    </Dialog>
  );
}
