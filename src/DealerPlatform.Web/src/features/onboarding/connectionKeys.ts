import { z } from "zod";
import { formatDate } from "../../app/dates";
import type { Connection } from "./types";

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

/** The request's credentials (`ProviderCredentials`): only the fields given. Built just before sending, never kept. */
export function twilioCredentials(values: TwilioKeysValues) {
  return {
    twilioAuthToken: values.authToken,
    ...(values.apiKeySid === "" ? {} : { twilioApiKeySid: values.apiKeySid, twilioApiKeySecret: values.apiKeySecret }),
  };
}

/** The server's field keys for the key fields (a field refused by its shape). */
export const credentialFields: Readonly<Record<string, string>> = {
  "credentials.twilioauthtoken": "authToken",
  "credentials.twilioapikeysid": "apiKeySid",
  "credentials.twilioapikeysecret": "apiKeySecret",
  "credentials.sendgridapikey": "apiKey",
};

/**
 * What a stored key shows, and nothing more: "Key ending 1234, set 9 Dec 2026 by you, verified". The ending is the last four characters
 * of the Auth Token (or SendGrid key) as the server keeps them; a key of 8 characters or fewer has no ending shown. Who set it is an
 * account id: "you" when it is the signed-in staff member's, else someone else (staff, or the dealer in their administration area).
 * Undefined when no key is stored.
 */
export function storedKeyWords(connection: Connection, myAccountId: string | undefined): string | undefined {
  if (connection.secretVersion === 0) return undefined;
  const hint = connection.secretHint;
  const ending = hint === null || hint === "****" ? "Key stored (too short to show its ending)" : `Key ending ${hint}`;
  const when = connection.secretSetAt === null ? "" : `, set ${formatDate(connection.secretSetAt)}`;
  const who = connection.secretSetBy === null ? "" : connection.secretSetBy === myAccountId ? " by you" : " by someone else (staff or the dealer)";
  const verified = connection.lastVerifiedAt === null ? "" : ", verified";
  return `${ending}${when}${who}${verified}`;
}
