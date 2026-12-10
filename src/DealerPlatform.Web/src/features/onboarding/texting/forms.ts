import { z } from "zod";

/** The US state and territory codes the server accepts (`SensitiveDataService.UsStateCodes`). */
export const usStateCodes: readonly string[] = [
  "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DE", "FL", "GA", "HI", "ID", "IL", "IN", "IA", "KS", "KY", "LA", "ME", "MD",
  "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH", "NJ", "NM", "NY", "NC", "ND", "OH", "OK", "OR", "PA", "RI", "SC",
  "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV", "WI", "WY", "DC", "PR", "GU", "VI", "AS", "MP",
];

// eslint-disable-next-line no-control-regex
const controlCharacters = /[\u0000-\u001f\u007f-\u009f]/;
const text = (label: string, max: number) =>
  z
    .string()
    .trim()
    .min(1, { error: `Enter the ${label}.` })
    .max(max, { error: `The ${label} can be up to ${String(max)} characters.` })
    .refine((value) => !controlCharacters.test(value), { error: `The ${label} cannot contain special control characters.` });

/**
 * The business details, with the server's rules (`OnboardingService.ValidateProfile`): legal name, street and city 1 to 200, contact
 * names 1 to 100, no control characters; tax ID (EIN) as NN-NNNNNNN or 9 digits; a US state or territory code; a ZIP or ZIP+4; one
 * email address with a dotted domain; a phone number; the website optional, an http(s) address of at most 200 characters.
 */
export const businessProfileSchema = z.object({
  legalName: text("legal name", 200),
  ein: z
    .string()
    .trim()
    .regex(/^(?:\d{2}-\d{7}|\d{9})$/, { error: "Enter the tax ID as 12-3456789 or 9 digits." }),
  street: text("street address", 200),
  city: text("city", 200),
  state: z
    .string()
    .trim()
    .refine((value) => usStateCodes.includes(value.toUpperCase()), { error: "Choose the state." }),
  postalCode: z
    .string()
    .trim()
    .regex(/^\d{5}(?:-\d{4})?$/, { error: "Enter a ZIP code as 12345 or 12345-6789." }),
  firstName: text("contact's first name", 100),
  lastName: text("contact's last name", 100),
  email: z
    .string()
    .trim()
    .regex(/^[^@\s]+@[^@\s]+\.[^@\s]+$/, { error: "Enter an email address like name@example.com." }),
  phone: z
    .string()
    .trim()
    .refine((value) => value.replace(/\D/g, "").length >= 10, { error: "Enter a phone number with its area code." }),
  website: z
    .string()
    .trim()
    .max(200, { error: "The website can be up to 200 characters." })
    .refine((value) => value === "" || /^https?:\/\/[^/\s]+\.[^/\s]+/i.test(value), { error: "Enter the website as https://example.com, or leave it empty." }),
});
export type BusinessProfileValues = z.input<typeof businessProfileSchema>;
export type BusinessProfileField = keyof BusinessProfileValues;

export const emptyBusinessProfile: BusinessProfileValues = {
  legalName: "",
  ein: "",
  street: "",
  city: "",
  state: "",
  postalCode: "",
  firstName: "",
  lastName: "",
  email: "",
  phone: "",
  website: "",
};

/** The fields in the order the form shows them. */
export const businessProfileFields: readonly BusinessProfileField[] = [
  "legalName",
  "ein",
  "street",
  "city",
  "state",
  "postalCode",
  "firstName",
  "lastName",
  "email",
  "phone",
  "website",
];

/** The server's error keys (JSON paths) for each field. */
const serverKeys: Readonly<Record<string, BusinessProfileField>> = {
  legalname: "legalName",
  ein: "ein",
  "address.street": "street",
  "address.city": "city",
  "address.state": "state",
  "address.postalcode": "postalCode",
  "contact.firstname": "firstName",
  "contact.lastname": "lastName",
  "contact.email": "email",
  "contact.phone": "phone",
  website: "website",
};

/** The words each field shows when the server refuses it (its own sentences never echo a value, but are written for engineers). */
const serverWords: Readonly<Record<BusinessProfileField, string>> = {
  legalName: "Check the legal name.",
  ein: "Enter the tax ID as 12-3456789 or 9 digits.",
  street: "Check the street address.",
  city: "Check the city.",
  state: "Choose the state.",
  postalCode: "Enter a ZIP code as 12345 or 12345-6789.",
  firstName: "Check the contact's first name.",
  lastName: "Check the contact's last name.",
  email: "Check the email address.",
  phone: "Check the phone number.",
  website: "Check the website, or leave it empty.",
};

/** The server's field errors on the form's fields; `other` counts keys that name no field (shown generally). */
export function mapProfileErrors(errors: Record<string, string[]>): { fields: Partial<Record<BusinessProfileField, string>>; other: number } {
  const fields: Partial<Record<BusinessProfileField, string>> = {};
  let other = 0;
  for (const key of Object.keys(errors)) {
    const field = serverKeys[key.toLowerCase()];
    if (field === undefined) other += 1;
    else fields[field] = serverWords[field];
  }
  return { fields, other };
}

/** The request body of the business details (`putBusinessProfile`), trimmed; an empty website is left out. */
export function profileBody(values: BusinessProfileValues, rooftopId: string | null) {
  const website = values.website.trim();
  return {
    rooftopId,
    legalName: values.legalName.trim(),
    ein: values.ein.trim(),
    address: { street: values.street.trim(), city: values.city.trim(), state: values.state.trim().toUpperCase(), postalCode: values.postalCode.trim() },
    contact: { firstName: values.firstName.trim(), lastName: values.lastName.trim(), email: values.email.trim(), phone: values.phone.trim() },
    ...(website === "" ? {} : { website }),
  };
}

/** Twilio's business types for the business registration (`OpsOnboardingEndpoints.BusinessTypes`). */
export const businessTypes: readonly string[] = [
  "Limited Liability Corporation",
  "Corporation",
  "Partnership",
  "Sole Proprietorship",
  "Co-operative",
  "Non-profit Corporation",
];

/** The brand's company types (`TwilioProvisioning.CompanyTypes`), with plain words. */
export const companyTypes: readonly { value: string; label: string }[] = [
  { value: "private", label: "Private company" },
  { value: "public", label: "Public company (listed on a stock exchange)" },
  { value: "non-profit", label: "Non-profit" },
  { value: "government", label: "Government" },
];

export const brandSchema = z
  .object({ companyType: z.string(), stockExchange: z.string().trim(), stockTicker: z.string().trim() })
  .superRefine((values, context) => {
    if (!companyTypes.some((c) => c.value === values.companyType)) context.addIssue({ code: "custom", path: ["companyType"], message: "Choose the company type." });
    if (values.companyType === "public" && values.stockExchange === "") context.addIssue({ code: "custom", path: ["stockExchange"], message: "Enter the stock exchange." });
    if (values.companyType === "public" && values.stockTicker === "") context.addIssue({ code: "custom", path: ["stockTicker"], message: "Enter the stock ticker." });
  });
export type BrandValues = z.input<typeof brandSchema>;

/** The campaign use cases (`TwilioProvisioning.UseCases`), with plain words. */
export const useCases: readonly { value: string; label: string }[] = [
  { value: "MIXED", label: "Mixed: replies, reminders and offers" },
  { value: "MARKETING", label: "Marketing: offers and promotions only" },
  { value: "CUSTOMER_CARE", label: "Customer care: replies to customers" },
  { value: "ACCOUNT_NOTIFICATION", label: "Account notifications" },
  { value: "DELIVERY_NOTIFICATION", label: "Delivery notifications" },
  { value: "LOW_VOLUME", label: "Low volume, mixed" },
];

export const minSamples = 2;
export const maxSamples = 5;
export const minSampleLength = 20;
export const maxSampleLength = 1024;

export const campaignSchema = z.object({
  useCase: z.string().refine((value) => useCases.some((u) => u.value === value), { error: "Choose what the dealer will text about." }),
  samples: z
    .array(
      z.object({
        text: z
          .string()
          .trim()
          .min(minSampleLength, { error: `Write at least ${String(minSampleLength)} characters.` })
          .max(maxSampleLength, { error: `A sample can be up to ${String(maxSampleLength).toLocaleString()} characters.` })
          .refine((value) => !controlCharacters.test(value), { error: "A sample must be one paragraph: no line breaks or special control characters." }),
      }),
    )
    .min(minSamples, { error: `Give at least ${String(minSamples)} sample messages.` })
    .max(maxSamples, { error: `Give at most ${String(maxSamples)} sample messages.` }),
});
export type CampaignValues = z.input<typeof campaignSchema>;

export const minThroughput = 1;
export const maxThroughput = 6000;
export const defaultThroughput = 60;

export const throughputSchema = z.object({
  perMinute: z
    .string()
    .trim()
    .regex(/^\d+$/, { error: `Enter a whole number from ${String(minThroughput)} to ${maxThroughput.toLocaleString("en-US")}.` })
    .refine((value) => Number(value) >= minThroughput && Number(value) <= maxThroughput, {
      error: `Enter a whole number from ${String(minThroughput)} to ${maxThroughput.toLocaleString("en-US")}.`,
    }),
  reason: z.string().trim().max(500, { error: "The reason can be up to 500 characters." }),
});
export type ThroughputValues = z.input<typeof throughputSchema>;

/** An area code: three digits, the first 2 to 9 (`TwilioProvisioning.NumberAsync`); empty for any local number. */
export const numberSchema = z.object({
  areaCode: z
    .string()
    .trim()
    .refine((value) => value === "" || /^[2-9]\d{2}$/.test(value), { error: "Enter three digits, the first from 2 to 9, or leave it empty." }),
});
export type NumberValues = z.input<typeof numberSchema>;

/** The test text's destination: a US phone number (the server normalises it; it must be a customer's). */
export const testTextSchema = z.object({
  to: z
    .string()
    .trim()
    .refine((value) => /^\+?1?\d{10}$/.test(value.replace(/[\s().-]/g, "")), { error: "Enter a US phone number with its area code." }),
});
export type TestTextValues = z.input<typeof testTextSchema>;

/** "+15550100001" as "(555) 010-0001"; anything else as it is. */
export function formatPhone(value: string): string {
  const digits = value.replace(/\D/g, "");
  const local = digits.length === 11 && digits.startsWith("1") ? digits.slice(1) : digits;
  return local.length === 10 ? `(${local.slice(0, 3)}) ${local.slice(3, 6)}-${local.slice(6)}` : value;
}

/** The fixed text of the onboarding test (`TwilioProvisioning.TestSendBody`). */
export function testTextBody(storeName: string): string {
  return `This is a test message from ${storeName} to confirm texting is set up. No reply is needed.`;
}
