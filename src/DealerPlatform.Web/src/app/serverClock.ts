/**
 * The server's clock as the browser sees it. Times the server sends (an impersonation session's `expiresAt`, a step's start) are its
 * own; the browser's clock can be off by minutes. A response's `Date` header gives the difference at the moment it was read.
 */

/** An offset beyond this is not believed (a wrong `Date` header, a proxy's cache): treated as none. */
export const maxClockOffsetMs = 60 * 60_000;

/** How far the server's clock (its `Date` header) is ahead of the injected one at `readAt`, however far; undefined without a header. */
export function rawClockOffset(dateHeader: string | null, readAt: number): number | undefined {
  const server = dateHeader === null ? Number.NaN : Date.parse(dateHeader);
  return Number.isNaN(server) ? undefined : server - readAt;
}

/** How far the server's clock (its `Date` header) is ahead of the injected one at `readAt`; 0 without a header or beyond an hour. */
export function clockOffset(dateHeader: string | null, readAt: number): number {
  const offset = rawClockOffset(dateHeader, readAt);
  if (offset === undefined) return 0;
  return Math.abs(offset) > maxClockOffsetMs ? 0 : offset;
}
