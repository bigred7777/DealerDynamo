import { z } from "zod";
import type { CustomerCreateRequest } from "../crmTypes";
import { customerWords } from "./customerWords";

/**
 * The New customer form (design 5.2 screen 7): its values, the checks that mirror the server's (`CustomerService.Validate`), the request
 * it sends and how the server's field errors find their rows. The server stays the authority: a phone number libphonenumber refuses, or
 * one nobody can have, comes back as its field error on the right row.
 */
export type ContactLabel = "Home" | "Work" | "Mobile" | "Other";
export const contactLabels: readonly ContactLabel[] = ["Home", "Work", "Mobile", "Other"];

export interface NewCustomerValues {
  type: "Individual" | "Business";
  firstName: string;
  lastName: string;
  companyName: string;
  emails: { address: string; label: ContactLabel }[];
  /** The row (as a string, a radio's value) of the primary email. */
  primaryEmail: string;
  phones: { number: string; label: ContactLabel }[];
  primaryPhone: string;
  /** The primary store's id. */
  store: string;
}

export const nameMax = 100;
export const companyMax = 200;
const emailMax = 254;
const words = customerWords.fields;

/** An email as the server stores it, or undefined when it is not one (it needs an "@" and at most 254 characters). */
export function emailKey(raw: string): string | undefined {
  const email = raw.trim().toLowerCase();
  return email.includes("@") && email.length <= emailMax ? email : undefined;
}

/**
 * A phone number's digits as one key (US numbers with or without the 1), or undefined when it cannot be a whole number or is one the
 * server refuses as junk (`ContactPoints.IsJunk`, Task 14 review m5): a national number that is one digit repeated, and in the North
 * American plan an area code or exchange starting with 0 or 1 (the 555 area code, for made-up numbers, is exempt from the exchange
 * rule). An extension written after the number ("x12", "ext. 12") is left out, as the server leaves it out.
 */
export function phoneKey(raw: string): string | undefined {
  const trimmed = raw.trim().replace(/\s*(?:x|ext\.?|extension)\s*\d+$/i, "");
  const digits = trimmed.replace(/\D/g, "");
  const plus = trimmed.startsWith("+");
  let national: string | undefined;
  if (!plus && digits.length === 10) national = digits;
  else if (digits.length === 11 && digits.startsWith("1")) national = digits.slice(1);
  if (national !== undefined) return junkNanp(national) ? undefined : `1${national}`;
  if (plus && digits.length >= 8 && digits.length <= 15) return junkElsewhere(digits) ? undefined : digits;
  return undefined;
}

const oneDigit = (digits: string) => digits.length > 1 && /^(\d)\1+$/.test(digits);

/** A 10-digit North American number no real person has. */
function junkNanp(national: string): boolean {
  const area = national.slice(0, 3);
  const exchange = national.slice(3, 6);
  return oneDigit(national) || area.startsWith("0") || area.startsWith("1") || (area !== "555" && (exchange.startsWith("0") || exchange.startsWith("1")));
}

/** Outside North America: the national number (after a country code of one to three digits) is one digit repeated. */
function junkElsewhere(digits: string): boolean {
  return [1, 2, 3].some((codeLength) => oneDigit(digits.slice(codeLength)));
}

const label = z.enum(["Home", "Work", "Mobile", "Other"]);

export const newCustomerSchema = z
  .object({
    type: z.enum(["Individual", "Business"]),
    firstName: z.string(),
    lastName: z.string(),
    companyName: z.string(),
    emails: z.array(z.object({ address: z.string(), label })),
    primaryEmail: z.string(),
    phones: z.array(z.object({ number: z.string(), label })),
    primaryPhone: z.string(),
    store: z.string(),
  })
  .superRefine((values, ctx) => {
    const blank = (value: string) => value.trim() === "";
    if (values.type === "Business" && blank(values.companyName)) {
      ctx.addIssue({ code: "custom", path: ["companyName"], message: words.companyRequired });
    }
    if (values.type === "Individual" && blank(values.firstName) && blank(values.lastName)) {
      ctx.addIssue({ code: "custom", path: ["lastName"], message: words.nameRequired });
    }
    for (const key of ["firstName", "lastName"] as const) {
      if (values[key].trim().length > nameMax) ctx.addIssue({ code: "custom", path: [key], message: words.atMost(String(nameMax)) });
    }
    if (values.type === "Business" && values.companyName.trim().length > companyMax) {
      ctx.addIssue({ code: "custom", path: ["companyName"], message: words.atMost(String(companyMax)) });
    }
    const seenEmails = new Set<string>();
    values.emails.forEach((row, i) => {
      if (blank(row.address)) return;
      const key = emailKey(row.address);
      if (key === undefined) ctx.addIssue({ code: "custom", path: ["emails", i, "address"], message: words.email });
      else if (seenEmails.has(key)) ctx.addIssue({ code: "custom", path: ["emails", i, "address"], message: words.repeated });
      else seenEmails.add(key);
    });
    const seenPhones = new Set<string>();
    values.phones.forEach((row, i) => {
      if (blank(row.number)) return;
      const key = phoneKey(row.number);
      if (key === undefined) ctx.addIssue({ code: "custom", path: ["phones", i, "number"], message: words.phone });
      else if (seenPhones.has(key)) ctx.addIssue({ code: "custom", path: ["phones", i, "number"], message: words.repeated });
      else seenPhones.add(key);
    });
  });

/** What is sent, and which form row each sent email and phone came from (blank rows are not sent). */
export interface NewCustomerRequest {
  body: CustomerCreateRequest;
  emailRows: number[];
  phoneRows: number[];
}

const orNull = (value: string) => (value.trim() === "" ? null : value.trim());

export function newCustomerRequest(values: NewCustomerValues): NewCustomerRequest {
  const emailRows = values.emails.flatMap((row, i) => (row.address.trim() === "" ? [] : [i]));
  const phoneRows = values.phones.flatMap((row, i) => (row.number.trim() === "" ? [] : [i]));
  const business = values.type === "Business";
  return {
    emailRows,
    phoneRows,
    body: {
      type: values.type,
      firstName: orNull(values.firstName),
      lastName: orNull(values.lastName),
      companyName: business ? orNull(values.companyName) : null,
      emails: emailRows.map((i) => ({
        address: values.emails[i]?.address.trim() ?? "",
        label: values.emails[i]?.label ?? "Other",
        isPrimary: String(i) === values.primaryEmail,
      })),
      phones: phoneRows.map((i) => ({
        number: values.phones[i]?.number.trim() ?? "",
        label: values.phones[i]?.label ?? "Mobile",
        isPrimary: String(i) === values.primaryPhone,
      })),
      primaryRooftopId: values.store === "" ? null : values.store,
    },
  };
}

/** A form field a server error is about, with the words to show; or a line for the form's banner. */
export type ServerProblem = { field: FieldPath; message: string } | { line: string };
export type FieldPath = "firstName" | "lastName" | "companyName" | `emails.${number}.address` | `phones.${number}.number`;

/**
 * The server's 400 field errors (`CustomerEndpoints.CreateAsync`), in the form's words and on the form's rows (`emails[1].address` is the
 * second email sent, which may be a later row of the form). Anything else becomes a banner line.
 */
export function serverProblems(errors: Record<string, string[]>, sent: NewCustomerRequest): ServerProblem[] {
  return Object.entries(errors).map(([key, messages]): ServerProblem => {
    const message = messages.join(" ");
    if (key === "companyName") return { field: key, message: message.startsWith("A business") ? words.companyRequired : words.atMost(String(companyMax)) };
    if (key === "lastName") return { field: key, message: message.startsWith("An individual") ? words.nameRequired : words.atMost(String(nameMax)) };
    if (key === "firstName") return { field: key, message: words.atMost(String(nameMax)) };
    const point = /^(emails|phones)\[(\d+)\]\.(address|number)$/.exec(key);
    if (point !== null) {
      const rows = point[1] === "emails" ? sent.emailRows : sent.phoneRows;
      const row = rows[Number(point[2])];
      if (row !== undefined) {
        // The server's repeat check normalises more than the form's (a trunk prefix, letter case): its "Listed more than once." is said so.
        const repeated = message.includes("more than once");
        return point[1] === "emails"
          ? { field: `emails.${String(row)}.address` as FieldPath, message: repeated ? words.repeated : words.email }
          : { field: `phones.${String(row)}.number` as FieldPath, message: repeated ? words.repeated : words.phoneNobody };
      }
    }
    return { line: customerWords.create.correctFields };
  });
}
