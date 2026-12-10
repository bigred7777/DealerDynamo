import type { AccountMode } from "../stepCatalog";

/**
 * What a successful first check of an own domain does at once, in plain words (the server's live rule, `ChannelLiveStatus`). Kept in
 * one place so the owner can change it: in managed mode a verified own domain makes the store (or every store without a domain of its
 * own, for the dealer's domain) send from it at once, even before the test email and Go live; in bring-your-own mode it sends only
 * once the test email is delivered and staff have put email live.
 */
export function verifyConsequence({
  mode,
  unit,
  domain,
  isGroup,
  dealerLive,
}: {
  mode: AccountMode;
  /** The store's name, or the dealer's for the dealer's domain. */
  unit: string;
  domain: string;
  isGroup: boolean;
  /** The dealer's email Go live step is done. */
  dealerLive: boolean;
}): string[] {
  const who = isGroup ? `every store of ${unit} without a domain of its own` : unit;
  if (mode === "managed") {
    return dealerLive
      ? [`Once the records check out, ${who} sends its email from ${domain} at once, instead of DealerDynamo's domain.`]
      : [
          `Once the records check out, ${who} sends email from ${domain} at once, even though the Test email and Go live steps are not done.`,
          "Do this only when the dealer is ready for that store to send email.",
        ];
  }
  return dealerLive
    ? [`Once the records check out, ${who} sends its email from ${domain} at once.`]
    : [`Once the records check out, ${who} can send from ${domain}. Nothing is sent until the test email is delivered and staff put email live.`];
}
