/**
 * The real clock, for pages that take an injected `now` (folders whose lint rule forbids reading the time directly). Tests pass
 * their own fixed clock instead.
 */
export const systemNow = (): Date => new Date();
