import type { MeResponse } from "../../../app/authContext";
import type { AssignablePerson, BoardVisit, UpQueueEntry } from "../crmTypes";
import { crmWords } from "../crmWords";
import { whenArrived } from "./showroomTime";
import { showroomWords } from "./showroomWords";

/** The customer as a row and the End visit dialog name them. */
export function customerOf(visit: BoardVisit): string {
  return visit.customerName === null || visit.customerName.trim() === "" ? crmWords.myDay.customerWithNoName : visit.customerName;
}

/** The salesperson's name; undefined when the visit has none. */
export function salespersonOf(visit: BoardVisit): string | undefined {
  return visit.salespersonId === null ? undefined : (visit.salespersonName ?? showroomWords.visits.nameUnavailable);
}

/** The name of a store's salesperson by their id, from what the page has read; undefined when nothing names them. */
export function nameOfSalesperson(
  userId: string,
  { me, queue, people }: { me: MeResponse; queue: readonly UpQueueEntry[] | undefined; people: readonly AssignablePerson[] | undefined },
): string | undefined {
  const same = (id: string) => id.toLowerCase() === userId.toLowerCase();
  if (same(me.userId)) return me.displayName;
  return (queue?.find((m) => same(m.userId)) ?? people?.find((p) => same(p.userId)))?.displayName;
}

/** Who has the customer of an open visit, and since when, in one sentence. */
export function whoHasThem(
  visit: { arrivedAt: string; salespersonId: string | null; salespersonName?: string | undefined },
  myId: string,
  nameOf: (userId: string) => string | undefined,
  now: Date,
  zone: string,
): string {
  const words = showroomWords.alreadyHere;
  const since = whenArrived(visit.arrivedAt, now, zone);
  if (visit.salespersonId === null) return words.withNobody(since);
  if (visit.salespersonId.toLowerCase() === myId.toLowerCase()) return words.withMe(since);
  return words.with(visit.salespersonName ?? nameOf(visit.salespersonId) ?? words.theirSalesperson, since);
}
