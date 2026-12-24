import { useId } from "react";
import { Button, Field, TextInput } from "../../../ui";
import { CustomerSearchField } from "../customers/CustomerSearchField";
import { showroomWords } from "./showroomWords";
import type { NewPerson, PersonErrors, PersonField } from "./walkInForm";
import { WalkInRadio } from "./WalkInRadio";
import styles from "./ShowroomPage.module.css";

const words = showroomWords.walkIn;

export interface ChosenCustomer {
  id: string;
  name: string;
}

export interface WalkInCustomerProps {
  /** The customer the dialog was opened for: they cannot be changed. */
  fixed: boolean;
  /** The person may search customers (`customer.read`); without it only a new one can be typed. */
  canFind: boolean;
  mode: "find" | "new";
  onMode: (mode: "find" | "new") => void;
  chosen: ChosenCustomer | undefined;
  onChosen: (customer: ChosenCustomer | undefined) => void;
  /** About the customer to choose: none chosen, or the chosen one is gone. */
  error: string | undefined;
}

/**
 * Who came in: find a customer, or type a new one (their fields are `NewPersonFields`, inside the dialog's form; the search has a form of
 * its own, so it stands outside).
 */
export function WalkInCustomer({ fixed, canFind, mode, onMode, chosen, onChosen, error }: WalkInCustomerProps) {
  const name = useId();
  if (fixed) {
    return (
      <div className={styles.choices}>
        <p className={styles.choicesLegend}>{words.customer}</p>
        <p className={styles.chosenName} dir="auto">
          {chosen?.name}
        </p>
      </div>
    );
  }
  return (
    <fieldset className={styles.choices}>
      <legend className={styles.choicesLegend}>{words.customer}</legend>
      {canFind && (
        <div className={styles.radios}>
          <WalkInRadio name={name} label={words.find} checked={mode === "find"} onChoose={() => { onMode("find"); }} />
          <WalkInRadio name={name} label={words.typed} checked={mode === "new"} onChoose={() => { onMode("new"); }} />
        </div>
      )}
      {mode === "find" &&
        (chosen === undefined ? (
          <CustomerSearchField onPick={onChosen} error={error} />
        ) : (
          <div className={styles.chosen}>
            <p className={styles.chosenName} dir="auto">
              {chosen.name}
            </p>
            <Button variant="secondary" data-field="chosen" onClick={() => { onChosen(undefined); }}>
              {words.another}
            </Button>
          </div>
        ))}
    </fieldset>
  );
}

export interface NewPersonFieldsProps {
  person: NewPerson;
  errors: PersonErrors;
  readOnly: boolean;
  onChange: (field: PersonField, value: string) => void;
}

const fields: readonly { field: PersonField; type: "text" | "tel" | "email" }[] = [
  { field: "firstName", type: "text" },
  { field: "lastName", type: "text" },
  { field: "phone", type: "tel" },
  { field: "email", type: "email" },
];

/** A new customer's name, phone and email, and what happens when they are one already. */
export function NewPersonFields({ person, errors, readOnly, onChange }: NewPersonFieldsProps) {
  const helpId = useId();
  return (
    <div role="group" aria-label={words.typed} aria-describedby={helpId} className={styles.newPerson}>
      {fields.map(({ field, type }) => (
        <Field key={field} label={words[field]} error={errors[field]}>
          <TextInput type={type} data-field={field} autoComplete="off" readOnly={readOnly} value={person[field]} onChange={(event) => { onChange(field, event.target.value); }} />
        </Field>
      ))}
      <p id={helpId} className={styles.help}>
        {words.matched}
      </p>
    </div>
  );
}
