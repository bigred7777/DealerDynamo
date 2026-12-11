/** What a reason code means and what to do about it, in plain words: one sentence each. */
export interface ReasonDescription {
  title: string;
  remedy: string;
}

/**
 * The reason codes of the staff guide (docs/operations/admin-console.md, section 7), in the guide's order and words, shortened to one
 * sentence each. When the guide's table gains a row, add it here and to src/test/fixtures/guideReasonCodes.ts.
 */
const reasons: Readonly<Record<string, ReasonDescription>> = {
  "tenant-inactive": {
    title: "The dealer is Suspended or Closed, so the message was not sent.",
    remedy: "Nothing to do unless the dealer should be live; if so, check the dealer's status.",
  },
  "tenant-closed": {
    title: "The dealer is Closed, so its status cannot change and no session can be started or renewed for it.",
    remedy: "Nothing can be done, because closing a dealer is final.",
  },
  "impersonation-expired": {
    title: "The session has ended, expired or reached 8 hours, so it cannot be renewed.",
    remedy: "Start a new session and give a reason.",
  },  "impersonation-ended": {
    title: "The session has been ended, by you or by another staff member, so this request was refused.",
    remedy: "Start a new session and give a reason.",
  },
  "impersonation-invalid": {
    title: "The session this request named is not one of your sessions for this dealer.",
    remedy: "Use your own session for this dealer, or start one.",
  },

  "account-mode-dealer-owned": {
    title: "This managed step was run for a channel that uses the dealer's own provider account.",
    remedy: "Use the bring-your-own steps instead.",
  },
  "account-mode-mismatch": {
    title: "The connection's kind (managed or bring-your-own) does not match the dealer's contract limit for this channel, or a connection of the other kind is still in use.",
    remedy: "Check the contract limit and the channel's connections; switching a live channel between modes needs engineering.",
  },
  "mode-switch-not-supported": {
    title: "The channel already has managed onboarding progress or was connected to a different provider account, so nothing was changed.",
    remedy: "Report it to engineering, because switching a live channel between modes or provider accounts needs engineering in this release.",
  },
  "account-changed": {
    title: "The keys belong to a different provider account than the one already connected, so nothing was stored.",
    remedy: "Ask the dealer for keys to the connected account.",
  },
  "dealer-owned-needs-verification": {
    title: "Keys for a bring-your-own account were sent through the route for managed accounts, which does not check them with the provider.",
    remedy: "Enter the keys through the bring-your-own route, and report it to engineering if you see this in normal use.",
  },
  "not-dealer-owned": {
    title: "A bring-your-own action was tried on a channel or connection that is managed.",
    remedy: "Check the contract limit and the connection.",
  },
  "connection-disabled": {
    title: "The connection is switched off, so the setting was not changed.",
    remedy: "Switch the connection on first, or change the connection that replaced it.",
  },
  "dealer-connection-missing": {
    title: "The dealer has no bring-your-own connection for this channel yet.",
    remedy: "Create the connection first.",
  },
  "dealer-keys-not-verified": {
    title: "The dealer's keys have not been entered and accepted yet.",
    remedy: "Have the dealer enter the keys.",
  },
  "twilio-auth-failed": {
    title: "Twilio did not accept the keys; if they were already connected, texting at this dealer has stopped.",
    remedy: "Ask the dealer for the current Auth Token or a Standard API key; texting resumes as soon as working keys are accepted.",
  },
  "twilio-forbidden": {
    title: "Twilio refused the key permission to read the connected messaging service during the regular check, but texting stays live.",
    remedy: "Ask the dealer to check the key's permissions; this clears by itself on the next good check.",
  },
  "twilio-account-not-active": {
    title: "The dealer's Twilio account is suspended or closed at Twilio.",
    remedy: "The dealer must reactivate it with Twilio, then enter the keys again.",
  },
  "twilio-account-mismatch": {
    title: "Twilio answered for a different account than the Account SID on the connection.",
    remedy: "Check the Account SID the dealer gave.",
  },
  "twilio-key-scope-missing": {
    title: "Twilio refused the keys permission to read the account's phone numbers or messaging services, so nothing was stored.",
    remedy: "Ask the dealer for a Standard API key.",
  },
  "sendgrid-auth-failed": {
    title: "SendGrid did not accept the API key; if it was already connected, email at this dealer has stopped.",
    remedy: "Ask the dealer for a working key with the required permissions.",
  },
  "sendgrid-scope-missing": {
    title: "The SendGrid key is missing one of the required permissions.",
    remedy: "Ask for a key with at least the required permissions, and preferably only those.",
  },
  "sendgrid-forbidden": {
    title: "SendGrid refused the key permission to read our webhook during the regular check, but email stays live.",
    remedy: "Ask the dealer to restore the key's permissions; this clears by itself on the next good check.",
  },
  "sendgrid-region-not-supported": {
    title: "The dealer's connection was created with the EU region setting, which this release does not support.",
    remedy: "Ask about the region before starting.",
  },
  "sendgrid-not-connected": {
    title: "A domain or test email step was tried before the dealer's SendGrid account was connected.",
    remedy: "Connect the dealer's SendGrid account first.",
  },
  "sendgrid-webhook-create-forbidden": {
    title: "SendGrid refused to let the key add our event webhook, so nothing was changed.",
    remedy: "Ask the dealer to check the key's permissions with SendGrid, then connect again.",
  },
  "sendgrid-suppression-forbidden": {
    title: "SendGrid refused to let the key lift a customer's unsubscribe after they opted back in to email.",
    remedy: "Report it to engineering; the customer's email may stay blocked at SendGrid until it is lifted.",
  },
  "provider-unreachable": {
    title: "The provider could not be reached to check the keys, so nothing was stored and the previous keys stay in force.",
    remedy: "Try again in a few minutes.",
  },
  "campaign-not-approved": {
    title: "The messaging service's texting campaign is not approved.",
    remedy: "The dealer must get the campaign approved in Twilio.",
  },
  "no-numbers": {
    title: "The messaging service has no phone numbers.",
    remedy: "The dealer must add their numbers to the service in Twilio.",
  },
  "service-not-found": {
    title: "The messaging service was not found in the dealer's Twilio account.",
    remedy: "Check the service with the dealer, and refresh the list.",
  },
  "webhooks-would-be-replaced": {
    title: "Connecting would replace webhook addresses that point to another system or to a different DealerDynamo connection, so nothing was changed.",
    remedy:
      "Agree with the dealer what will stop working, or find out which DealerDynamo connection uses it, then connect again and confirm the replacement.",
  },
  "webhooks-changed": {
    title: "Someone changed or removed our webhook in the dealer's account, so that channel is no longer live at the dealer.",
    remedy: "Connect the same messaging service (Twilio) or account (SendGrid) again.",
  },
  "webhook-limit-reached": {
    title: "The dealer's SendGrid plan has no free event webhook slot, so nothing was changed.",
    remedy: "The dealer removes one of their webhooks, then you connect again.",
  },
  "adopted-service-missing": {
    title: "The connected messaging service no longer exists in the dealer's Twilio account, so texting is no longer live.",
    remedy: "Find out what happened with the dealer, because the service cannot be swapped for another in this release.",
  },
  "service-already-adopted": {
    title: "A different messaging service is already connected for this dealer.",
    remedy: "Ask engineering, because this needs engineering in this release; connecting the same service again is fine.",
  },
  "inbound-webhook-on-number": {
    title: "The messaging service is set to use each number's own incoming text webhook.",
    remedy: "The dealer switches that setting off in Twilio, then you connect again.",
  },
  "inbound-method-not-post": {
    title: "The messaging service delivers incoming texts by a method other than POST.",
    remedy: "The dealer changes it to POST in Twilio, then you connect again.",
  },
  "number-not-in-service": {
    title: "The number is not in the connected messaging service.",
    remedy: "The dealer adds it to the service in Twilio, or you choose another number.",
  },
  "number-assigned-to-another-rooftop": {
    title: "The number is already assigned to another store.",
    remedy: "Choose another number for this store.",
  },
  "number-already-assigned": {
    title: "The number is already in use as an incoming address, by another store or by another dealer.",
    remedy: "Release or reassign that address and try again, or report it to engineering if no store of this dealer has it.",
  },
  "numbers-per-rooftop-exceeded": {
    title: "The store already has as many numbers as its contract allows.",
    remedy: "Raise the store's number limit first, if the contract allows.",
  },
  "own-domain-required": {
    title: "This needs a verified domain of the store's or the group's own, and there is none yet.",
    remedy: "Verify the dealer's domain first.",
  },
  "channel-not-live": {
    title: "The store cannot send on this channel yet because its onboarding is not finished.",
    remedy: "Finish the remaining steps for that store.",
  },
  "provider-outcome-unknown": {
    title: "The provider did not answer clearly whether the change was made.",
    remedy: "Run the same step again, because it checks before it changes anything.",
  },
  "provider-unavailable": {
    title: "The provider is temporarily unavailable.",
    remedy: "Try again later.",
  },
};

/** What a reason code means and what to do; an unknown code gets a generic entry that shows the code itself. */
export function describeReason(code: string | undefined): ReasonDescription {
  if (code === undefined || code === "") {
    return { title: "The request was refused.", remedy: "Try again, and report it to engineering if it keeps happening." };
  }
  if (Object.hasOwn(reasons, code)) {
    const known = reasons[code];
    if (known !== undefined) {
      return known;
    }
  }
  return { title: `The request was refused with code ${code}.`, remedy: "Report the code to engineering if it keeps happening." };
}
