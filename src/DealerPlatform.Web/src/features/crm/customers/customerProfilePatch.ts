/**
 * The keys `PATCH /api/customers/{id}` accepts (`CustomerEndpoints.PatchAsync`; the document leaves its body open, so the type lives here).
 * A key present sets the field, null clears an optional one, an absent key is left alone.
 */
export type CustomerProfilePatch = Partial<{
  type: "Individual" | "Business";
  firstName: string | null;
  lastName: string | null;
  companyName: string | null;
  preferredLanguage: string | null;
  preferredContactMethod: "Call" | "Sms" | "Email" | null;
  lifecycleStage: "Prospect" | "Customer" | "Lost";
  possibleDuplicate: boolean;
  primaryRooftopId: string | null;
}>;

/** The profile form's values: text as typed, "" for none in the choices. */
export interface ProfileValues {
  type: "Individual" | "Business";
  firstName: string;
  lastName: string;
  companyName: string;
  /** "" for no preference. */
  preferredContactMethod: "" | "Call" | "Sms" | "Email";
  lifecycleStage: "Prospect" | "Customer" | "Lost";
  /** "" for no primary store. */
  primaryRooftopId: string;
}

const text = (value: string) => (value.trim() === "" ? null : value.trim());

/**
 * Only what the person changed, compared with the values the form opened with (or was reloaded with). Never the whole profile: an
 * unchanged primary store at a store the person may not write at would be refused (404), and a field someone else changed meanwhile
 * must not be put back.
 */
export function profilePatch(opened: ProfileValues, typed: ProfileValues): CustomerProfilePatch {
  const patch: CustomerProfilePatch = {};
  if (typed.type !== opened.type) patch.type = typed.type;
  for (const key of ["firstName", "lastName", "companyName"] as const) {
    if (text(typed[key]) !== text(opened[key])) patch[key] = text(typed[key]);
  }
  if (typed.preferredContactMethod !== opened.preferredContactMethod) {
    patch.preferredContactMethod = typed.preferredContactMethod === "" ? null : typed.preferredContactMethod;
  }
  if (typed.lifecycleStage !== opened.lifecycleStage) patch.lifecycleStage = typed.lifecycleStage;
  if (typed.primaryRooftopId.toLowerCase() !== opened.primaryRooftopId.toLowerCase()) {
    patch.primaryRooftopId = typed.primaryRooftopId === "" ? null : typed.primaryRooftopId;
  }
  return patch;
}
