import { z } from "zod";
import { planOptions } from "./plans";
import { timeZoneOptions } from "./timeZones";

/**
 * The new-dealer form's rules: exactly the server's (`OpsEndpoints.CreateTenantAsync`): every field required, trimmed, and no longer
 * than its column after trimming; the email needs an "@" and nothing more. The selects only offer values the server accepts.
 */
export const nameMax = 100;
export const dealerCodeMax = 40;
export const emailMax = 320;

const text = (empty: string, tooLong: string, max: number) => z.string().trim().min(1, empty).max(max, tooLong);
const oneOf = (values: readonly string[], message: string) =>
  z.string().refine((value) => values.includes(value), { error: message });

export const createDealerSchema = z.object({
  name: text("Enter the dealer group name.", `The dealer group name can be up to ${String(nameMax)} characters.`, nameMax),
  rooftopName: text("Enter the first store's name.", `The first store's name can be up to ${String(nameMax)} characters.`, nameMax),
  dealerCode: text("Enter the dealer code.", `The dealer code can be up to ${String(dealerCodeMax)} characters.`, dealerCodeMax),
  timeZone: oneOf(
    timeZoneOptions.map((o) => o.windowsId),
    "Choose a time zone.",
  ),
  planCode: oneOf(
    planOptions.map((p) => p.code),
    "Choose a plan.",
  ),
  adminDisplayName: text(
    "Enter the administrator's name.",
    `The administrator's name can be up to ${String(nameMax)} characters.`,
    nameMax,
  ),
  adminEmail: text(
    "Enter the administrator's email address.",
    `The email address can be up to ${String(emailMax)} characters.`,
    emailMax,
  ).refine((value) => value.includes("@"), { error: "Enter an email address with an @, like name@example.com." }),
});

export type CreateDealerValues = z.infer<typeof createDealerSchema>;
export type CreateDealerField = keyof CreateDealerValues;

/** The fields in the order the form shows them (focus goes to the first one in error). */
export const createDealerFields: readonly CreateDealerField[] = [
  "name",
  "rooftopName",
  "dealerCode",
  "timeZone",
  "planCode",
  "adminDisplayName",
  "adminEmail",
];

/** Other spellings a server error key might use for a field (compared in lower case). */
const aliases: Readonly<Record<string, CreateDealerField>> = {
  "admin.email": "adminEmail",
  "admin.displayname": "adminDisplayName",
  "admin.name": "adminDisplayName",
  "rooftop.name": "rooftopName",
  "rooftop.dealercode": "dealerCode",
  "plan.code": "planCode",
  timezone: "timeZone",
};

export interface MappedServerErrors {
  /** Messages for the form's fields, as the server wrote them. */
  fields: Partial<Record<CreateDealerField, string>>;
  /** Messages whose key names no field: shown in the banner, so nothing is dropped. */
  other: string[];
}

/** Sorts a server `errors` map onto the form's fields: keys compared without regard to case, nested names through `aliases`. */
export function mapServerErrors(errors: Record<string, string[]>): MappedServerErrors {
  const fields: Partial<Record<CreateDealerField, string>> = {};
  const other: string[] = [];
  for (const [key, messages] of Object.entries(errors)) {
    const lower = key.toLowerCase().replace(/^\$\./, "");
    const field = createDealerFields.find((f) => f.toLowerCase() === lower) ?? (Object.hasOwn(aliases, lower) ? aliases[lower] : undefined);
    const message = messages.join(" ");
    if (field === undefined) {
      other.push(message);
    } else {
      fields[field] = fields[field] === undefined ? message : `${fields[field]} ${message}`;
    }
  }
  return { fields, other };
}
