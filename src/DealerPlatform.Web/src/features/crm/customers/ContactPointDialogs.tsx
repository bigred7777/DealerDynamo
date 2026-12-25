import { useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Checkbox, Dialog, Field, Select, TextInput } from "../../../ui";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome } from "../crmProblems";
import { useReadAgain } from "../readAgain";
import { contactLabels, emailKey, phoneKey, type ContactLabel } from "./customerForm";
import { customerWords } from "./customerWords";
import { useAddEmail, useAddPhone, useClearBounce, useRemovePoint } from "./customerWrites";
import styles from "./customers.module.css";

const words = customerWords.points;

/** What a dialog says when its write did not go through: the line, and whether it may have gone through after all. */
interface Refused {
  line: string;
  unclear?: boolean | undefined;
}

/**
 * A refusal's words for a contact point write: a 404 or 409 is about the point, the rest as every CRM screen says it. No answer, or a
 * 5xx that is not the API's own "unavailable", may have been saved (Task 13 review I3): the customer is read again and the person is
 * asked to check it first.
 */
async function refusalOf(error: unknown, auth: { refresh: () => Promise<void> }, again: ReturnType<typeof useReadAgain>, customerId: string): Promise<Refused> {
  if (isUnclearOutcome(error)) {
    return { line: (await again.record(crmKeys.customer(customerId))) ? words.unclear.next : words.unclear.notRead, unclear: true };
  }
  if (error instanceof ApiError && error.status === 404) return { line: words.gone };
  if (error instanceof ApiError && error.status === 409) return { line: words.changedMeanwhile };
  if (error instanceof ApiError && error.status === 403) void auth.refresh();
  return { line: crmErrorMessage(error) };
}

/** Adds a phone number or an email address, with its label and whether it becomes the primary one. */
export function AddPointDialog({ customerId, point, onClose }: { customerId: string; point: "email" | "phone"; onClose: () => void }) {
  const phone = point === "phone";
  const addEmail = useAddEmail();
  const addPhone = useAddPhone();
  const add = phone ? addPhone : addEmail;
  const auth = useAuth();
  const again = useReadAgain();
  const runOnce = useSingleFlight();
  const formId = useId();
  const inputRef = useRef<HTMLInputElement>(null);
  const [value, setValue] = useState("");
  const [label, setLabel] = useState<ContactLabel>(phone ? "Mobile" : "Other");
  const [primary, setPrimary] = useState(false);
  const [fieldError, setFieldError] = useState<string | undefined>(undefined);
  const busy = add.isPending || again.reading;
  const [refusal, setRefusal] = useState<Refused | undefined>(undefined);

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      setRefusal(undefined);
      const valid = phone ? phoneKey(value) !== undefined : emailKey(value) !== undefined;
      if (!valid) {
        setFieldError(phone ? customerWords.fields.phone : customerWords.fields.email);
        inputRef.current?.focus();
        return;
      }
      setFieldError(undefined);
      try {
        await add.mutateAsync({ id: customerId, value: value.trim(), label, isPrimary: primary });
        onClose();
      } catch (error) {
        if (isSessionEnded(error)) return;
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined && ("number" in error.fieldErrors || "address" in error.fieldErrors)) {
          setFieldError(phone ? customerWords.fields.phoneNobody : customerWords.fields.email);
          inputRef.current?.focus();
          return;
        }
        if (error instanceof ApiError && error.status === 409) {
          setRefusal({ line: phone ? words.hasPhone : words.hasEmail });
          return;
        }
        setRefusal(await refusalOf(error, auth, again, customerId));
      }
    });
  };

  return (
    <Dialog
      title={phone ? words.addPhone : words.addEmail}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.cancel}
          </Button>
          <Button variant="primary" type="submit" form={formId} busy={busy}>
            {words.add}
          </Button>
        </>
      }
    >
      <form id={formId} className={styles.dialogForm} noValidate onSubmit={submit}>
        {refusal !== undefined && (
          <Banner tone="bad" title={refusal.unclear === true ? words.unclear.title : words.notAdded}>
            <p>{refusal.line}</p>
          </Banner>
        )}
        <Field label={phone ? words.phoneField : words.emailField} required error={fieldError}>
          <TextInput
            ref={inputRef}
            type={phone ? "tel" : "email"}
            autoComplete="off"
            value={value}
            onChange={(event) => {
              setValue(event.target.value);
            }}
          />
        </Field>
        <Field label={words.label}>
          <Select
            value={label}
            onChange={(event) => {
              setLabel(event.target.value as ContactLabel);
            }}
          >
            {contactLabels.map((option) => (
              <option key={option} value={option}>
                {customerWords.labels[option]}
              </option>
            ))}
          </Select>
        </Field>
        <Checkbox
          label={phone ? words.makePrimary.phone : words.makePrimary.email}
          checked={primary}
          onChange={(event) => {
            setPrimary(event.target.checked);
          }}
        />
      </form>
    </Dialog>
  );
}

export interface RemovePointDialogProps {
  customerId: string;
  point: "email" | "phone";
  pointId: string;
  shown: string;
  primary: boolean;
  onClose: () => void;
  /** Where focus goes when the dialog closes (the removed point's row is gone). */
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/** Removes a phone number or an email address; the server makes another one the primary when this was it. */
export function RemovePointDialog({ customerId, point, pointId, shown, primary, onClose, returnFocusTo }: RemovePointDialogProps) {
  const remove = useRemovePoint();
  const auth = useAuth();
  const again = useReadAgain();
  const runOnce = useSingleFlight();
  const busy = remove.isPending || again.reading;
  const [refusal, setRefusal] = useState<Refused | undefined>(undefined);
  const confirm = () =>
    runOnce(async () => {
      setRefusal(undefined);
      try {
        await remove.mutateAsync({ id: customerId, pointId, kind: point });
        onClose();
      } catch (error) {
        if (isSessionEnded(error)) return;
        setRefusal(await refusalOf(error, auth, again, customerId));
      }
    });
  return (
    <Dialog
      title={words.removeTitle[point]}
      description={primary ? `${words.removeText(shown)} ${words.nextPrimary[point]}` : words.removeText(shown)}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.cancel}
          </Button>
          <Button variant="danger" busy={busy} onClick={() => void confirm()}>
            {words.remove}
          </Button>
        </>
      }
    >
      {refusal !== undefined && (
        <Banner tone="bad" title={refusal.unclear === true ? words.unclear.title : words.notRemoved}>
          <p>{refusal.line}</p>
        </Banner>
      )}
    </Dialog>
  );
}

/** Clears an email's bounce: the server clears it for every customer of the dealership with that address, which the dialog says. */
export function ClearBounceDialog({
  customerId,
  pointId,
  onClose,
  returnFocusTo,
}: {
  customerId: string;
  pointId: string;
  onClose: () => void;
  /** Where focus goes when the dialog closes ("Clear the bounce" is gone after it). */
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}) {
  const clear = useClearBounce();
  const auth = useAuth();
  const again = useReadAgain();
  const runOnce = useSingleFlight();
  const busy = clear.isPending || again.reading;
  const [refusal, setRefusal] = useState<Refused | undefined>(undefined);
  const confirm = () =>
    runOnce(async () => {
      setRefusal(undefined);
      try {
        await clear.mutateAsync({ id: customerId, pointId });
        onClose();
      } catch (error) {
        if (isSessionEnded(error)) return;
        setRefusal(await refusalOf(error, auth, again, customerId));
      }
    });
  return (
    <Dialog
      title={words.clearTitle}
      description={words.clearText}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.cancel}
          </Button>
          <Button variant="primary" busy={busy} onClick={() => void confirm()}>
            {words.clearBounce}
          </Button>
        </>
      }
    >
      {refusal !== undefined && (
        <Banner tone="bad" title={refusal.unclear === true ? words.unclear.title : words.notCleared}>
          <p>{refusal.line}</p>
        </Banner>
      )}
    </Dialog>
  );
}
