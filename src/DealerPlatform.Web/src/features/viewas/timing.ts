/**
 * The server's session timing (`ImpersonationSessions.DefaultLifetime` and `MaxLifetime`; `config/viewAsTiming.test.ts` reads them
 * from the C# file) and the banner's warning.
 */
export const sessionLifetimeMs = 30 * 60_000;
export const sessionMaximumMs = 8 * 60 * 60_000;
/** From this much time left the banner warns (once) and offers "Stay 30 more minutes". */
export const warningMs = 5 * 60_000;
