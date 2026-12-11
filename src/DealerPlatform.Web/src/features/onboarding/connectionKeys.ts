import { formatDate } from "../../app/dates";
import type { Connection } from "./types";

// The rules are shared with the dealer's keys form (Plan 7 Task 8).
export {
  credentialFields,
  maxKeyLength,
  sendGridKeysSchema,
  twilioCredentials,
  twilioKeysSchema,
  type SendGridKeysValues,
  type TwilioKeysValues,
} from "../shared/providerKeys";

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
