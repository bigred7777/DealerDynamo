/**
 * The store a person chose in the CRM area (design 5.1: "kept for the session"). Kept in this tab's `sessionStorage` under
 * `dd.crm.store.<userId>`, as the store's id and nothing else: no name, nothing about a customer. It survives a reload and goes with
 * the tab. It is only ever a suggestion: the CRM area checks it against the stores `/api/me` lists now (`chooseStore`).
 *
 * It lives here, beside the session, because the session forgets it: `AuthProvider` removes every kept store when a session ends in
 * this tab (sign-out from any area, expiry, another tab's sign-out, a different account found), where it also clears the query cache.
 * A browser that refuses storage simply keeps the choice in memory.
 */
const prefix = "dd.crm.store.";

const keyFor = (userId: string) => `${prefix}${userId.toLowerCase()}`;

function storage(): Storage | undefined {
  try {
    return globalThis.sessionStorage;
  } catch {
    return undefined;
  }
}

/** The kept store id for this user, if any. */
export function readStoreChoice(userId: string): string | undefined {
  try {
    return storage()?.getItem(keyFor(userId)) ?? undefined;
  } catch {
    return undefined;
  }
}

/** Keeps `storeId` as this user's choice. */
export function writeStoreChoice(userId: string, storeId: string): void {
  try {
    storage()?.setItem(keyFor(userId), storeId);
  } catch {
    // Storage full or refused: the choice lasts as long as the page.
  }
}

/** Forgets every kept store in this tab, whoever chose it (a session has ended). */
export function forgetAllStoreChoices(): void {
  try {
    const kept = storage();
    if (kept === undefined) return;
    const keys: string[] = [];
    for (let index = 0; index < kept.length; index += 1) {
      const key = kept.key(index);
      if (key?.startsWith(prefix) === true) keys.push(key);
    }
    for (const key of keys) kept.removeItem(key);
  } catch {
    // Nothing kept, or nothing can be removed.
  }
}
