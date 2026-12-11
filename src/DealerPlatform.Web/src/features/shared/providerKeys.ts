import { z } from "zod";

/**
 * The rules of a provider key entry, shared by the staff console's keys form (`onboarding/ConnectionKeysForm`) and the dealer's
 * (`admin/providers/DealerKeysForm`). Pure: no request, no words about who is typing.
 */

// eslint-disable-next-line no-control-regex
const controlCharacters = /[\u0000-\u001f\u007f-\u009f]/;
export const maxKeyLength = 512;

/** One key field with the server's rules (`ProviderConnectionService.ValidateCredentials`): not blank, at most 512, no control characters or edge spaces. */
const key = (label: string) =>
  z
    .string()
    .max(maxKeyLength, { error: `The ${label} can be up to ${String(maxKeyLength)} characters.` })
    .refine((value) => !controlCharacters.test(value), { error: `The ${label} cannot contain special control characters.` })
    .refine((value) => value === value.trim(), { error: `Remove the spaces at the start or end of the ${label}.` });

/** Twilio: the Auth Token is required; the API key SID and secret go together or not at all. */
export const twilioKeysSchema = z
  .object({ authToken: key("Auth Token"), apiKeySid: key("API key SID"), apiKeySecret: key("API key secret") })
  .superRefine((values, context) => {
    if (values.authToken === "") context.addIssue({ code: "custom", path: ["authToken"], message: "Enter the Auth Token." });
    if (values.apiKeySid !== "" && values.apiKeySecret === "") context.addIssue({ code: "custom", path: ["apiKeySecret"], message: "Enter the API key secret too, or empty the API key SID." });
    if (values.apiKeySid === "" && values.apiKeySecret !== "") context.addIssue({ code: "custom", path: ["apiKeySid"], message: "Enter the API key SID too, or empty the API key secret." });
  });
export type TwilioKeysValues = z.input<typeof twilioKeysSchema>;

/** SendGrid: the API key is required. */
export const sendGridKeysSchema = z.object({ apiKey: key("API key") }).superRefine((values, context) => {
  if (values.apiKey === "") context.addIssue({ code: "custom", path: ["apiKey"], message: "Enter the API key." });
});
export type SendGridKeysValues = z.input<typeof sendGridKeysSchema>;

/** The fields of either form (one form holds both sets; the provider decides which are shown and checked). */
export type ProviderKeyValues = TwilioKeysValues & SendGridKeysValues;
export type KeyProvider = "Twilio" | "SendGrid";

/** Every field empty. */
export const emptyKeyValues: Readonly<ProviderKeyValues> = { authToken: "", apiKeySid: "", apiKeySecret: "", apiKey: "" };

/** The fields that hold a secret (the API key SID is not one). */
export const secretKeyFields = ["authToken", "apiKeySecret", "apiKey"] as const;

/** The request's credentials (`ProviderCredentials`): only the fields given. */
export type ProviderCredentialsBody = { twilioAuthToken: string; twilioApiKeySid?: string; twilioApiKeySecret?: string } | { sendGridApiKey: string };

/** The request's credentials (`ProviderCredentials`): only the fields given. Built just before sending, never kept. */
export function twilioCredentials(values: TwilioKeysValues) {
  return {
    twilioAuthToken: values.authToken,
    ...(values.apiKeySid === "" ? {} : { twilioApiKeySid: values.apiKeySid, twilioApiKeySecret: values.apiKeySecret }),
  };
}

/** The credentials for `provider` from the form's values. */
export function credentialsOf(provider: KeyProvider, values: ProviderKeyValues): ProviderCredentialsBody {
  return provider === "Twilio" ? twilioCredentials(values) : { sendGridApiKey: values.apiKey };
}

/** The server's field keys for the key fields (a field refused by its shape). */
export const credentialFields: Readonly<Record<string, string>> = {
  "credentials.twilioauthtoken": "authToken",
  "credentials.twilioapikeysid": "apiKeySid",
  "credentials.twilioapikeysecret": "apiKeySecret",
  "credentials.sendgridapikey": "apiKey",
};
