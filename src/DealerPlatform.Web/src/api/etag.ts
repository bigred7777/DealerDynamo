/**
 * Optimistic concurrency. Reads answer `ETag: "<version>"`; an update sends it back as `If-Match`. The API refuses an update
 * without `If-Match` with 428 and one whose version is no longer current with 412 (see `isStaleWrite`).
 */

/** The `If-Match` header for an update, from the ETag of the last read: pass it as `params.header`. */
export function ifMatch(etag: string): { "If-Match": string } {
  return { "If-Match": etag };
}

/** The response's `ETag` header, if it has one. */
export function readEtag(response: Response): string | undefined {
  const etag = response.headers.get("ETag");
  return etag === null || etag === "" ? undefined : etag;
}

/**
 * The `If-Match` header for an update, from a `rowVersion` field of a response body (raw base64, such as `AAAAAAAAB9E=`). The API
 * accepts only a quoted value, as the `ETag` header carries it, so a raw row version sent as it is would be refused with 412 every
 * time: this quotes it. A value that is already quoted (an ETag) is refused here, because it is a programming error to mix the two.
 */
export function ifMatchFromRowVersion(rowVersion: string): { "If-Match": string } {
  if (!/^[A-Za-z0-9+/]+={0,2}$/.test(rowVersion)) {
    throw new Error("ifMatchFromRowVersion expects a raw base64 row version; use ifMatch() for an ETag header value.");
  }
  return { "If-Match": `"${rowVersion}"` };
}
