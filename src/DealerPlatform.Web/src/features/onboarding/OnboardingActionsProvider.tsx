import { useMemo, useRef, useState, type ReactNode } from "react";
import { ActionStoreContext, type ActionStore, type TaggedOutcome, type WizardHost } from "./actionStore";
import { describeStepError } from "./onboardingReasons";
import type { Channel } from "./types";
import type { ActionOutcome } from "./useProvisioningAction";

/** A domain check's entry: the verify step's key and the domain (domains are not case-sensitive). */
const checkedKey = (key: string, domain: string) => `${key}|${domain.toLowerCase()}`;

/** A step key's channel: its track is the key's start (`EmailGroup:group/test-send`). */
const channelOfKey = (key: string): Channel => (key.startsWith("Email") ? "Email" : "Sms");

function summary(outcome: ActionOutcome<unknown>, channel: Channel): string {
  switch (outcome.kind) {
    case "done":
      return outcome.already ? "it was already under way" : "it finished";
    case "unconfirmed":
      return "we could not confirm whether it worked";
    case "busy":
      return "it did not start, because another setup step was running";
    case "stale":
    case "forbidden":
      return "nothing was changed";
    case "refused":
      return outcome.code === undefined ? "it was refused" : describeStepError(outcome.code, channel).title;
  }
}

/**
 * Keeps a dealer's onboarding action store (`actionStore.ts`). Rendered by the dealer's page around its tabs and keyed by the dealer's
 * id there, so a minutes-long action keeps its busy state and shows its result when the person comes back to the tab, and nothing
 * carries over to another dealer.
 */
export function OnboardingActionsProvider({ children }: { children: ReactNode }) {
  const busyKeys = useRef(new Set<string>());
  const serial = useRef(0);
  const host = useRef<WizardHost | undefined>(undefined);
  const [entries, setEntries] = useState<{ busy: ReadonlySet<string>; outcomes: ReadonlyMap<string, TaggedOutcome> }>({
    busy: new Set(),
    outcomes: new Map(),
  });
  const [checked, setChecked] = useState<ReadonlySet<string>>(() => new Set());
  const store = useMemo<ActionStore>(
    () => ({
      busy: (key) => entries.busy.has(key),
      outcome: (key) => entries.outcomes.get(key),
      begin: (key) => {
        if (busyKeys.current.has(key)) return false;
        busyKeys.current.add(key);
        const busy = new Set(busyKeys.current);
        setEntries((previous) => {
          const outcomes = new Map(previous.outcomes);
          outcomes.delete(key);
          return { busy, outcomes };
        });
        return true;
      },
      finish: (key, title, outcome, extra = {}) => {
        busyKeys.current.delete(key);
        const busy = new Set(busyKeys.current);
        const onScreen = host.current?.currentKey() === key;
        if (outcome !== undefined && !onScreen) host.current?.announce(`${title}: ${summary(outcome, channelOfKey(key))}.`);
        serial.current += 1;
        const next = serial.current;
        setEntries((previous) => {
          const outcomes = new Map(previous.outcomes);
          if (outcome === undefined) outcomes.delete(key);
          else outcomes.set(key, { outcome, serial: next, focus: onScreen, signature: extra.signature, unread: extra.unread, unreadAfter: extra.unreadAfter });
          return { busy, outcomes };
        });
      },
      shown: (key, shownSerial) => {
        setEntries((previous) => {
          const entry = previous.outcomes.get(key);
          if (entry === undefined || entry.serial !== shownSerial || !entry.focus) return previous;
          const outcomes = new Map(previous.outcomes);
          outcomes.set(key, { ...entry, focus: false });
          return { ...previous, outcomes };
        });
      },
      clear: (key) => {
        setEntries((previous) => {
          if (!previous.outcomes.has(key)) return previous;
          const outcomes = new Map(previous.outcomes);
          outcomes.delete(key);
          return { ...previous, outcomes };
        });
      },
      expectChange: (key, words) => {
        host.current?.expectChange(key, words);
      },
      attach: (next) => {
        host.current = next;
        return () => {
          if (host.current === next) host.current = undefined;
        };
      },
      checkedDomain: (key, domain) => checked.has(checkedKey(key, domain)),
      noteCheckedDomain: (key, domain) => {
        setChecked((previous) => (previous.has(checkedKey(key, domain)) ? previous : new Set(previous).add(checkedKey(key, domain))));
      },
      forgetCheckedDomains: (key) => {
        setChecked((previous) => {
          const kept = [...previous].filter((entry) => !entry.startsWith(`${key}|`));
          return kept.length === previous.size ? previous : new Set(kept);
        });
      },
    }),
    [entries, checked],
  );
  return <ActionStoreContext.Provider value={store}>{children}</ActionStoreContext.Provider>;
}
