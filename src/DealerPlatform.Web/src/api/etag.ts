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
