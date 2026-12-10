/**
 * The eight permissions a dealer's SendGrid API key needs (staff guide 6.1; the server's `ProviderKeyVerifier.SendGridRequiredScopes`,
 * checked by `config/sendGridPermissions.test.ts`), each with the guide's reason.
 */
export const sendGridPermissions: readonly { scope: string; why: string }[] = [
  { scope: "mail.send", why: "to send email" },
  { scope: "user.username.read", why: "to tell which SendGrid account the key belongs to" },
  { scope: "user.webhooks.event.settings.read", why: "to read the account's event webhooks" },
  { scope: "user.webhooks.event.settings.update", why: "to set up and sign our event webhook" },
  { scope: "whitelabel.read", why: "to look up the dealer's sending domain" },
  { scope: "whitelabel.create", why: "to set up the dealer's sending domain" },
  { scope: "whitelabel.update", why: "to verify the dealer's sending domain" },
  { scope: "suppression.bounces.delete", why: "to lift a bounce when staff clear an address" },
];
