import { z } from "zod";
import type { StartVisitRequest } from "../crmTypes";
import { emailKey, nameMax, phoneKey } from "../customers/customerForm";
import { customerWords } from "../customers/customerWords";
import { showroomWords } from "./showroomWords";

/**
 * The Log a walk-in form (CRM showroom design 5.3): a new customer's checks, which mirror the server's (`ShowroomEndpoints`), the request,
 * and how the server's field errors find their fields. What is typed is customer data: it goes into the request body only.
 */
const words = customerWords.fields;

export interface NewPerson {
  firstName: string;
  lastName: string;
  phone: string;
  email: string;
}
export type PersonField = keyof NewPerson;
export const emptyPerson: NewPerson = { firstName: "", lastName: "", phone: "", email: "" };

const blank = (value: string) => value.trim() === "";
const name = z.string().refine((value) => value.trim().length <= nameMax, words.atMost(String(nameMax)));

export const newPersonSchema = z.object({
  firstName: name,
  lastName: name,
  phone: z.string().refine((value) => blank(value) || phoneKey(value) !== undefined, words.phone),
  email: z.string().refine((value) => blank(value) || emailKey(value) !== undefined, words.email),
});

export type PersonErrors = Partial<Record<PersonField, string>>;

/** What is wrong with a typed customer, by field; empty when nothing is. */
export function personErrors(person: NewPerson): PersonErrors {
  const errors: PersonErrors = {};
  // One of the two names is enough: that is about both, so it is not a rule of either field.
  if (blank(person.firstName) && blank(person.lastName)) errors.lastName = words.nameRequired;
  const checked = newPersonSchema.safeParse(person);
  for (const issue of checked.error?.issues ?? []) errors[issue.path[0] as PersonField] ??= issue.message;
  return errors;
}

export type UpType = NonNullable<StartVisitRequest["upType"]>;
export const upTypes: readonly UpType[] = ["Fresh", "BeBack", "Appointment"];

export interface WalkIn {
  storeId: string;
  /** An existing customer, or one typed here. */
  customer: { id: string } | { person: NewPerson };
  upType: UpType;
  /** undefined: whoever is next up. */
  salespersonId: string | undefined;
}

const orNull = (value: string) => (blank(value) ? null : value.trim());

/** The `startShowroomVisit` body. No opportunity is ever sent: the server joins the newest open one or opens one (design 5.3, 4). */
export function walkInRequest({ storeId, customer, upType, salespersonId }: WalkIn): StartVisitRequest {
  const typed = "person" in customer ? customer.person : undefined;
  return {
    rooftopId: storeId,
    customerId: "id" in customer ? customer.id : null,
    newCustomer: typed === undefined ? null : { firstName: orNull(typed.firstName), lastName: orNull(typed.lastName), phone: orNull(typed.phone), email: orNull(typed.email) },
    upType,
    salespersonId: salespersonId ?? null,
  };
}

/** The dialog's fields a refusal can be about: the typed customer's, the chosen customer, the salesperson. */
export type WalkInField = PersonField | "customer" | "person";

/** The server's 400 field errors in the dialog's words; `other` when one is about something the dialog has no field for. */
export function walkInProblems(errors: Record<string, string[]>, person: NewPerson): { fields: Partial<Record<WalkInField, string>>; other: boolean } {
  const known: Record<string, [WalkInField, string]> = {
    "newCustomer.firstName": ["firstName", words.atMost(String(nameMax))],
    "newCustomer.lastName": ["lastName", blank(person.firstName) && blank(person.lastName) ? words.nameRequired : words.atMost(String(nameMax))],
    "newCustomer.phone": ["phone", words.phoneNobody],
    "newCustomer.email": ["email", words.email],
    salespersonId: ["person", showroomWords.walkIn.personRefused],
    customerId: ["customer", showroomWords.walkIn.customerGone],
  };
  const fields: Partial<Record<WalkInField, string>> = {};
  let other = false;
  for (const key of Object.keys(errors)) {
    const found = known[key];
    if (found === undefined) other = true;
    else fields[found[0]] = found[1];
  }
  return { fields, other };
}
