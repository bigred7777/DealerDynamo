import type { AccountMode } from "../stepCatalog";

const stepNames: Readonly<Record<"test-send" | "live", string>> = { "test-send": "Test email", live: "Go live" };

/** "the Test email step", "the Test email and Go live steps". */
function stepsWords(notDone: readonly ("test-send" | "live")[]): string {
  const names = notDone.map((n) => stepNames[n]);
  return names.length === 1 ? `the ${names[0] ?? ""} step is` : `the ${names.join(" and ")} steps are`;
}

/**
 * What a successful first check of an own domain does at once, in plain words (the server's live rule, `ChannelLiveStatus`). Kept in
 * one place so the owner can change it: in managed mode a verified own domain makes the store (or every store without a domain of its
 * own, for the dealer's domain) send from it at once, even before the test email and Go live; in bring-your-own mode it sends only
 * once the test email is delivered and staff have put email live. `notDone`: the dealer's Test email and Go live steps not done yet,
 * named in the words (none: the dealer's email is live).
 */
export function verifyConsequence({
  mode,
  unit,
  domain,
  isGroup,
  notDone,
}: {
  mode: AccountMode;
  /** The store's name, or the dealer's for the dealer's domain. */
  unit: string;
  domain: string;
  isGroup: boolean;
  notDone: readonly ("test-send" | "live")[];
}): string[] {
  const who = isGroup ? `every store of ${unit} without a domain of its own` : unit;
  if (mode === "managed") {
    return notDone.length === 0
      ? [`Once the records check out, ${who} sends its email from ${domain} at once, instead of DealerDynamo's domain.`]
      : [
          `Once the records check out, ${who} sends email from ${domain} at once, even though ${stepsWords(notDone)} not done.`,
          `Do this only when the dealer is ready for ${isGroup ? "those stores" : "that store"} to send email.`,
        ];
  }
  return notDone.length === 0
    ? [`Once the records check out, ${who} sends its email from ${domain} at once.`]
    : [`Once the records check out, ${who} can send from ${domain}. Nothing is sent until ${stepsWords(notDone)} done.`];
}
