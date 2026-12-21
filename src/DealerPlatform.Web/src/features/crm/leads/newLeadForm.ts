import { z } from "zod";
import type { components } from "../../../api/schema";
import type { LeadSourceOption } from "../crmTypes";
import { emailKey, phoneKey } from "../customers/customerForm";
import { leadWords } from "./leadWords";

const words = leadWords.newLead;

export type CreateLeadRequest = components["schemas"]["LeadManualLeadRequest"];
export type LeadCategory = LeadSourceOption["category"];
export type NewLeadType = NonNullable<CreateLeadRequest["type"]>;

/** The categories, Phone first (a hand-entered lead is mostly a phone-up), then as a person meets them. */
export const newLeadCategories: readonly LeadCategory[] = ["Phone", "WalkIn", "Internet", "Referral", "Event", "Service", "Marketing"];
/** The types, Sales first. */
export const newLeadTypes: readonly NewLeadType[] = ["Sales", "Service", "Parts", "Finance"];

/**
 * The server's limits (`LeadEndpoints.CreateAsync`), and the lead's own columns for make and model (the server does not check those).
 * `textShown` is deliberate (Task 14 review m5): the server takes any length, but the evidence it keeps of what a customer was told
 * holds at most 2000 characters (`ConsentEvidence.MaxDisclosureLength`), so the form keeps a hand-entered note to the same size.
 */
export const newLeadLimits = { sourceName: 100, name: 100, make: 100, model: 100, tradeIn: 500, comments: 4000, textShown: 2000 } as const;

/**
 * The form as typed. Free text here (names, contact points, the trade-in, comments, what the customer was told) is customer data: it
 * goes only into the request body, never into a key, the address, storage, the console or an announcement.
 */
export interface NewLeadValues {
  store: string;
  sourceName: string;
  category: LeadCategory;
  type: NewLeadType;
  firstName: string;
  lastName: string;
  email: string;
  phone: string;
  year: string;
  make: string;
  model: string;
  tradeIn: string;
  comments: string;
  /** "The customer agreed to be contacted". */
  consent: boolean;
  /** Texts to the form's phone number, or email to its email address (no call consent here, as on the customer page). */
  consentChannel: "Sms" | "Email";
  textShown: string;
}

export function defaultNewLeadValues(store: string): NewLeadValues {
  return {
    store,
    sourceName: "",
    category: "Phone",
    type: "Sales",
    firstName: "",
    lastName: "",
    email: "",
    phone: "",
    year: "",
    make: "",
    model: "",
    tradeIn: "",
    comments: "",
    consent: false,
    consentChannel: "Sms",
    textShown: "",
  };
}

/** The dealership's source with this name (trimmed, letter case ignored, as the server's lookup), if listed. */
export function knownSource(name: string, sources: readonly LeadSourceOption[]): LeadSourceOption | undefined {
  const wanted = name.trim().toLowerCase();
  return wanted === "" ? undefined : sources.find((s) => s.name.toLowerCase() === wanted);
}

const blank = (value: string) => value.trim() === "";

/** The form's rules, the server's (`LeadEndpoints.CreateAsync`) and the lead's columns; `maxYear` from the injected clock (next year). */
export function newLeadSchema(maxYear: number) {
  return z
    .object({
      store: z.string(),
      sourceName: z.string(),
      category: z.enum(["Internet", "Phone", "WalkIn", "Referral", "Event", "Service", "Marketing"]),
      type: z.enum(["Sales", "Service", "Parts", "Finance"]),
      firstName: z.string(),
      lastName: z.string(),
      email: z.string(),
      phone: z.string(),
      year: z.string(),
      make: z.string(),
      model: z.string(),
      tradeIn: z.string(),
      comments: z.string(),
      consent: z.boolean(),
      consentChannel: z.enum(["Sms", "Email"]),
      textShown: z.string(),
    })
    .superRefine((values, ctx) => {
      const issue = (path: keyof NewLeadValues, message: string) => {
        ctx.addIssue({ code: "custom", path: [path], message });
      };
      const source = values.sourceName.trim();
      if (source === "") issue("sourceName", words.sourceRequired);
      else if (source.length > newLeadLimits.sourceName) issue("sourceName", words.atMost(newLeadLimits.sourceName));
      for (const key of ["firstName", "lastName"] as const) {
        if (values[key].trim().length > newLeadLimits.name) issue(key, words.atMost(newLeadLimits.name));
      }
      const emailWrong = !blank(values.email) && emailKey(values.email) === undefined;
      const phoneWrong = !blank(values.phone) && phoneKey(values.phone) === undefined;
      if (emailWrong) issue("email", words.emailError);
      if (phoneWrong) issue("phone", words.phoneError);
      if (blank(values.email) && blank(values.phone)) {
        if (!(values.consent && values.consentChannel === "Email")) issue("email", words.contactRequired);
      }
      if (values.consent) {
        if (values.consentChannel === "Sms" && blank(values.phone)) issue("phone", words.consentPhone);
        if (values.consentChannel === "Email" && blank(values.email)) issue("email", words.consentEmail);
        const told = values.textShown.trim();
        if (told === "") issue("textShown", words.textShownRequired);
        else if (told.length > newLeadLimits.textShown) issue("textShown", words.atMost(newLeadLimits.textShown));
      }
      const year = values.year.trim();
      if (year !== "" && (!/^\d{4}$/.test(year) || Number(year) < 1900 || Number(year) > maxYear)) issue("year", words.yearError(maxYear));
      if (values.make.trim().length > newLeadLimits.make) issue("make", words.atMost(newLeadLimits.make));
      if (values.model.trim().length > newLeadLimits.model) issue("model", words.atMost(newLeadLimits.model));
      if (values.tradeIn.trim().length > newLeadLimits.tradeIn) issue("tradeIn", words.atMost(newLeadLimits.tradeIn));
      if (values.comments.trim().length > newLeadLimits.comments) issue("comments", words.atMost(newLeadLimits.comments));
    });
}

const orNull = (value: string) => (value.trim() === "" ? null : value.trim());

/**
 * The `createLead` body. `vehicle` and `consent` are sent as null when unused (the server's record takes them so); only the year, make
 * and model are sent (the lead keeps no more); a known source sends its own category (the server keeps it anyway); consent is for the
 * form's own phone number or email address, captured now (the injected clock). No received time: the server stamps it.
 */
export function newLeadRequest(values: NewLeadValues, sources: readonly LeadSourceOption[], at: Date): CreateLeadRequest {
  const year = values.year.trim();
  const vehicle =
    year === "" && blank(values.make) && blank(values.model)
      ? null
      : { year: year === "" ? null : Number(year), make: orNull(values.make), model: orNull(values.model), trim: null, vin: null, stockNumber: null, isNew: null };
  return {
    rooftopId: values.store,
    sourceName: values.sourceName.trim(),
    category: knownSource(values.sourceName, sources)?.category ?? values.category,
    type: values.type,
    person: { firstName: orNull(values.firstName), lastName: orNull(values.lastName), email: orNull(values.email), phone: orNull(values.phone), postalCode: null },
    vehicle,
    tradeIn: orNull(values.tradeIn),
    comments: orNull(values.comments),
    consent: values.consent
      ? {
          channel: values.consentChannel,
          contactPoint: (values.consentChannel === "Sms" ? values.phone : values.email).trim(),
          textShown: values.textShown.trim(),
          capturedAt: at.toISOString(),
        }
      : null,
  };
}

export type NewLeadField = keyof NewLeadValues;
export type NewLeadProblem = { field: NewLeadField; message: string } | { line: string };

/** The server's field errors (`errors` of a 400) on the form's fields, in the form's words; anything else as one line. */
export function newLeadProblems(errors: Record<string, string[]>, values: NewLeadValues): NewLeadProblem[] {
  const contactField: NewLeadField = values.consentChannel === "Sms" ? "phone" : "email";
  const mapped: Record<string, { field: NewLeadField; message: string }> = {
    person: { field: "email", message: words.contactRequired },
    "person.email": { field: "email", message: words.emailError },
    "person.phone": { field: "phone", message: words.phoneError },
    "person.firstName": { field: "firstName", message: words.atMost(newLeadLimits.name) },
    "person.lastName": { field: "lastName", message: words.atMost(newLeadLimits.name) },
    sourceName: { field: "sourceName", message: words.sourceServer },
    comments: { field: "comments", message: words.atMost(newLeadLimits.comments) },
    tradeIn: { field: "tradeIn", message: words.atMost(newLeadLimits.tradeIn) },
    "consent.textShown": { field: "textShown", message: words.textShownRequired },
    "consent.contactPoint": { field: contactField, message: contactField === "phone" ? words.consentPhone : words.consentEmail },
  };
  const problems: NewLeadProblem[] = [];
  let line = false;
  for (const key of Object.keys(errors)) {
    const found = mapped[key];
    if (found !== undefined) problems.push(found);
    else line = true;
  }
  if (line) problems.push({ line: words.checkForm });
  return problems;
}
