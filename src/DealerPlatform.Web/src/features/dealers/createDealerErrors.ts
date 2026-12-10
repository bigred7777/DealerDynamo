/**
 * Plain wording for the sentences `POST /ops/tenants` sends in a 400's `detail` (OpsEndpoints.CreateTenantAsync and its `Map` of
 * the procedure's errors). The server's own sentences name body properties in camelCase, so they never reach staff as written: a
 * sentence not listed here gets the generic fallback.
 */
const knownDetails: readonly { matches: (detail: string) => boolean; words: string }[] = [
  { matches: (d) => d === "Unknown plan.", words: "The plan was not accepted. Choose a plan from the list and try again." },
  { matches: (d) => d === "Unknown time zone.", words: "The time zone was not accepted. Choose a time zone from the list and try again." },
  {
    // "name, planCode, rooftopName, dealerCode, timeZone, adminEmail (an address) and adminDisplayName are required." and the
    // procedure's "A required value is missing." (a value that was blank once trimmed).
    matches: (d) => d.endsWith(" are required.") || d === "A required value is missing.",
    words: "A field is empty, too long, or the email address has no @. Check the form and try again.",
  },
];

export const createRefusalFallback = "The dealer could not be created. Check the form and try again.";

/** The words for a create refused with this `serverDetail` (or none). */
export function createRefusalWords(serverDetail: string | undefined): string {
  if (serverDetail === undefined) return createRefusalFallback;
  return knownDetails.find((known) => known.matches(serverDetail))?.words ?? createRefusalFallback;
}
