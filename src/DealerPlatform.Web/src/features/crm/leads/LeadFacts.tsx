import { useCrmArea } from "../area/useCrmArea";
import { formatStoreDateTime } from "../crmTime";
import type { AssignablePerson, LeadDetail } from "../crmTypes";
import { responseAfter, vehicleOf } from "./leadFormat";
import { leadWords } from "./leadWords";
import styles from "./LeadPage.module.css";

const words = leadWords;
const same = (a: string | null | undefined, b: string | null | undefined) => a != null && b != null && a.toLowerCase() === b.toLowerCase();
export interface LeadFactsProps {
  lead: LeadDetail;
  /** The lead's store's zone: every time here is on its clock. */
  zone: string;
  storeName: string;
  /** The people who can be given leads at the lead's store, when read (for the BDC agent's name: the server sends none). */
  people: readonly AssignablePerson[] | undefined;
  /** Whether reading those people failed (the BDC agent then reads "Name unavailable", not an empty value). */
  peopleFailed?: boolean | undefined;
}

/**
 * The lead's facts (design 5.2 screen 3): source, type, vehicle of interest, trade-in, received and first response on the lead's
 * store's clock (measured from the release of a lead held while the account was paused, as the dashboard does), who it is assigned
 * to (names as the server sends them, "Name unavailable" included) and its BDC agent. Never an id, an address or a number.
 */
export function LeadFacts({ lead, zone, storeName, people, peopleFailed = false }: LeadFactsProps) {
  const { can } = useCrmArea();
  const vehicle = vehicleOf(lead);
  const clockFrom = lead.releasedAt ?? lead.receivedAt;
  const bdcName =
    lead.bdcUserId === null
      ? undefined
      : people === undefined
        ? peopleFailed
          ? words.nameUnavailable
          : undefined
        : (people.find((p) => same(p.userId, lead.bdcUserId))?.displayName ?? words.bdcGone);
  const assigned =
    lead.assignedUserId === null
      ? can("lead.assign", lead.rooftopId)
        ? words.notAssigned
        : `${words.notAssigned} ${words.managerCanAssign(storeName)}`
      : (lead.assignedUserDisplayName ?? words.nameUnavailable);
  return (
    <dl className={styles.facts} aria-label={words.facts}>
      <div className={styles.fact}>
        <dt>{words.source}</dt>
        <dd>{lead.leadSourceName}</dd>
      </div>
      <div className={styles.fact}>
        <dt>{words.type}</dt>
        <dd>{words.typeName[lead.type]}</dd>
      </div>
      <div className={styles.fact}>
        <dt>{words.vehicle}</dt>
        <dd>{vehicle === "" ? words.notGiven : vehicle}</dd>
      </div>
      <div className={styles.fact}>
        <dt>{words.tradeIn}</dt>
        <dd dir="auto">{lead.tradeInDescription === null || lead.tradeInDescription.trim() === "" ? words.none : lead.tradeInDescription}</dd>
      </div>
      <div className={styles.fact}>
        <dt>{words.received}</dt>
        <dd>{formatStoreDateTime(lead.receivedAt, zone)}</dd>
      </div>
      {lead.releasedAt !== null && (
        <div className={styles.fact}>
          <dt>{words.clockStarted}</dt>
          <dd>{words.held(formatStoreDateTime(lead.releasedAt, zone))}</dd>
        </div>
      )}
      <div className={styles.fact}>
        <dt>{words.firstResponse}</dt>
        <dd>
          {lead.firstResponseAt === null
            ? words.noResponse
            : words.respondedAt(formatStoreDateTime(lead.firstResponseAt, zone), responseAfter(clockFrom, lead.firstResponseAt))}
        </dd>
      </div>
      <div className={styles.fact}>
        <dt>{words.assignedTo}</dt>
        <dd>{assigned}</dd>
      </div>
      {lead.bdcUserId !== null && (
        <div className={styles.fact}>
          <dt>{words.bdcAgent}</dt>
          <dd>{bdcName ?? ""}</dd>
        </div>
      )}
    </dl>
  );
}
