import { sendGridScopes } from "../../../shared/sendGridPermissions";

/**
 * The eight permissions a dealer's SendGrid API key needs (staff guide 6.1; the server's `ProviderKeyVerifier.SendGridRequiredScopes`,
 * checked by `config/sendGridPermissions.test.ts`), each with the guide's reason. Shared with the dealer's keys form, which gives its own reasons.
 */
export const sendGridPermissions: readonly { scope: string; why: string }[] = sendGridScopes.map(({ scope, staffWhy }) => ({ scope, why: staffWhy }));
