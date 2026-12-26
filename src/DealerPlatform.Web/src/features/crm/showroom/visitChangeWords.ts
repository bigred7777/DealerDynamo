import { crmWords } from "../crmWords";
import type { VisitChangeRefusal } from "./handOver";
import { showroomWords } from "./showroomWords";

const words = showroomWords.visitChange;

export interface RefusalWords {
  title: string;
  line?: string | undefined;
}

/**
 * What the page says when a visit's salesperson was not told (`told`: their name), or the visit was not handed over (undefined), as things
 * stand now: `listReadAt` is when the open visits on screen were read, and a list that could not be read may have been since. Undefined:
 * nothing is said.
 */
export function refusalWords(refusal: VisitChangeRefusal, told: string | undefined, listReadAt: number): RefusalWords | undefined {
  const notDone = told === undefined ? words.notHandedOver : words.notTold(told);
  const read = (since: number | undefined) => (since !== undefined && listReadAt <= since ? words.notRead : words.readAgain);
  switch (refusal.kind) {
    case "ignored":
      return undefined;
    case "changed":
      return { title: words.changed, line: read(refusal.readSince) };
    case "unclear":
      return { title: told === undefined ? words.unclearHandOver : words.unclearTold(told), line: read(refusal.readSince) };
    case "nobodyAvailable":
      return { title: notDone, line: words.nobodyElse };
    case "cannotTake":
      return { title: notDone, line: words.cannotTake };
    case "lostAccess":
      return { title: crmWords.problems.forbidden };
    case "notDone":
      return { title: notDone, line: refusal.line };
  }
}

/** The same in one toast that names the store, when what asked for it has gone: the reason, but nothing about a list nobody sees. */
export function refusalElsewhere(refusal: VisitChangeRefusal, told: string | undefined, store: string): string | undefined {
  const said = refusalWords(refusal, told, 0);
  if (said === undefined) return undefined;
  const why = refusal.kind === "changed" || refusal.kind === "unclear" ? undefined : said.line;
  return words.elsewhere(store, why === undefined ? said.title : `${said.title} ${why}`);
}
