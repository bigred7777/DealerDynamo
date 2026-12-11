/**
 * The eight permissions a dealer's SendGrid API key needs (staff guide 6.1; the server's `ProviderKeyVerifier.SendGridRequiredScopes`,
 * checked in order by `config/sendGridPermissions.test.ts`), each with its reason in the staff console's words and in the dealer's.
 */
export const sendGridScopes: readonly { scope: string; staffWhy: string; dealerWhy: string }[] = [
  { scope: "mail.send", staffWhy: "to send email", dealerWhy: "to send your email" },
  { scope: "user.username.read", staffWhy: "to tell which SendGrid account the key belongs to", dealerWhy: "to tell which SendGrid account the key belongs to" },
  { scope: "user.webhooks.event.settings.read", staffWhy: "to read the account's event webhooks", dealerWhy: "to read your account's event webhooks" },
  { scope: "user.webhooks.event.settings.update", staffWhy: "to set up and sign our event webhook", dealerWhy: "to set up and sign DealerDynamo's event webhook" },
  { scope: "whitelabel.read", staffWhy: "to look up the dealer's sending domain", dealerWhy: "to look up your sending domain" },
  { scope: "whitelabel.create", staffWhy: "to set up the dealer's sending domain", dealerWhy: "to set up your sending domain" },
  { scope: "whitelabel.update", staffWhy: "to verify the dealer's sending domain", dealerWhy: "to verify your sending domain" },
  { scope: "suppression.bounces.delete", staffWhy: "to lift a bounce when staff clear an address", dealerWhy: "to lift a bounce when DealerDynamo clears an address" },
];
