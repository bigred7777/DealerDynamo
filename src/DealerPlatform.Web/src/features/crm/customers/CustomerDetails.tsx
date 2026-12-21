import { useId, useState, type ReactNode } from "react";
import { Link } from "react-router";
import { paths } from "../../../app/paths";
import { Button, Pill } from "../../../ui";
import { formatPhone } from "../../shared/phone";
import { useCrmArea } from "../area/useCrmArea";
import { formatDay, formatStoreDate } from "../crmTime";
import { useWorkspace } from "../workspace/workspaceContext";
import type { CustomerConsentView, CustomerEmailView, CustomerPhoneView } from "../crmTypes";
import { ConsentDialog } from "./ConsentDialog";
import { AddPointDialog, ClearBounceDialog, RemovePointDialog } from "./ContactPointDialogs";
import { ProfileDialog } from "./ProfileDialog";
import type { CustomerRead } from "./customerQueries";
import { customerDisplayName, customerWords } from "./customerWords";
import styles from "./customers.module.css";

const words = customerWords;

/** The dialog open on the Details tab, if any. */
type Open =
  | { kind: "consent"; channel: "Sms" | "Email"; status: "OptIn" | "OptOut"; point: string; shown: string; pointId: string }
  | { kind: "add"; point: "email" | "phone" }
  | { kind: "remove"; point: "email" | "phone"; pointId: string; shown: string; primary: boolean }
  | { kind: "clearBounce"; pointId: string; shown: string }
  | { kind: "profile" };

/** The latest consent row for `channel` (the server sends the latest per channel and point). */
const latest = (consents: readonly CustomerConsentView[], channel: CustomerConsentView["channel"]) => consents.find((c) => c.channel === channel);

function Card({ title, action, children }: { title: string; action?: ReactNode; children: ReactNode }) {
  const headingId = useId();
  return (
    <section aria-labelledby={headingId} className={styles.card}>
      <div className={styles.cardHead}>
        <h2 id={headingId} className={styles.heading}>
          {title}
        </h2>
        {action}
      </div>
      {children}
    </section>
  );
}

function Rows<T>({ items, row, rowKey }: { items: readonly T[]; row: (item: T) => ReactNode; rowKey: (item: T) => string }) {
  if (items.length === 0) return <p className={styles.note}>{words.records.none}</p>;
  return (
    <ul className={styles.rows}>
      {items.map((item) => (
        <li key={rowKey(item)} className={styles.row}>
          {row(item)}
        </li>
      ))}
    </ul>
  );
}

interface PointRowProps {
  /** The point's record id: where focus goes back to after a dialog about it (never its number or address). */
  id: string;
  shown: string;
  label: string;
  primary: boolean;
  channel: "Sms" | "Email";
  consent: CustomerConsentView | undefined;
  /** Extra lines under the consent (a bounce, "asked not to be called"). */
  extra?: ReactNode;
  /** The buttons, when the person may change this point. */
  actions?: ReactNode;
  day: (instant: string) => string;
}

/** One phone number or email address: the point, its label, "Primary", its consent in words, and the actions the person may take. */
function PointRow({ id, shown, label, primary, channel, consent, extra, actions, day }: PointRowProps) {
  const pointId = useId();
  const consentLine =
    consent === undefined
      ? words.consent.none(channel)
      : consent.status === "OptIn"
        ? words.consent.agreed(channel, day(consent.capturedAt))
        : words.consent.optedOut(channel, day(consent.capturedAt));
  return (
    <>
      <div className={styles.rowTop}>
        {/* Focusable by script only: focus comes back here after a dialog when the point has no action left. */}
        <span id={pointId} className={styles.point} data-point-id={id} tabIndex={-1}>
          {shown}
        </span>
        <span className={styles.muted}>{label}</span>
        {primary && <Pill tone="neutral">{words.points.primary}</Pill>}
      </div>
      <p className={styles.consent}>{consentLine}</p>
      {consent?.status === "OptOut" && <p className={styles.consent}>{words.consent.onlyCustomer[channel]}</p>}
      {extra}
      {actions !== undefined && (
        <div className={styles.rowActions} role="group" aria-labelledby={pointId}>
          {actions}
        </div>
      )}
    </>
  );
}

/**
 * The Details tab of the customer page (design 5.2 screen 6): phone numbers and email addresses with their consent in plain words, the
 * profile, then the customer's leads and opportunities at the person's stores, vehicles, deals and repair orders (read only). Every
 * control needs `customer.write` at some store (the server checks it at any store); a person without it sees the same facts and no
 * control. An opted-out point offers no way to opt back in: only the customer can (design 2, 5.3). A customer's "do not call" is shown,
 * read only; nothing records or changes call consent here.
 */
export function CustomerDetails({ read, onReload }: { read: CustomerRead; onReload: () => void }) {
  const { me, canAnywhere } = useCrmArea();
  // The workspace's zone: the acting store's (on a lead page, the lead's store, as every other time there: final review B Minor 7).
  const { zone } = useWorkspace();
  const [open, setOpen] = useState<Open | undefined>(undefined);
  const { customer } = read;
  const canWrite = canAnywhere("customer.write");
  const day = (instant: string) => formatStoreDate(instant, zone);
  const storeName = (id: string) => me.rooftops.find((s) => s.rooftopId.toLowerCase() === id.toLowerCase())?.name ?? words.records.otherStore;
  const close = () => {
    setOpen(undefined);
  };
  // A dialog's opener is often gone after the re-read (an agreement removes "Record agreement", Remove removes the row): focus goes to
  // the point's first remaining action, else its text; after a removal, to the section's Add button (WCAG 2.4.3).
  // Asked only when the dialog closes; record ids are unique on the page and there is one Details tab.
  const focusPoint = (id: string) => (): HTMLElement | null => {
    const text = document.querySelector<HTMLElement>(`[data-point-id="${id}"]`);
    return text?.closest("li")?.querySelector<HTMLElement>('[role="group"] button') ?? text;
  };
  const focusSection = (point: "email" | "phone") => (): HTMLElement | null => document.querySelector<HTMLElement>(`[data-add="${point}"]`);

  const consentButtons = (channel: "Sms" | "Email", consent: CustomerConsentView | undefined, point: string, shown: string, pointId: string) =>
    consent?.status === "OptOut" ? null : (
      <>
        {consent === undefined && (
          <Button
            variant="link"
            onClick={() => {
              setOpen({ kind: "consent", channel, status: "OptIn", point, shown, pointId });
            }}
          >
            {words.consent.recordAgreement}
          </Button>
        )}
        <Button
          variant="link"
          onClick={() => {
            setOpen({ kind: "consent", channel, status: "OptOut", point, shown, pointId });
          }}
        >
          {words.consent.askedToStop}
        </Button>
      </>
    );

  const phoneRow = (phone: CustomerPhoneView) => {
    const shown = formatPhone(phone.number);
    const texts = latest(phone.consents, "Sms");
    const noCalls = latest(phone.consents, "Call")?.status === "OptOut";
    return (
      <PointRow
        id={phone.id}
        shown={shown}
        label={words.labels[phone.label]}
        primary={phone.isPrimary}
        channel="Sms"
        consent={texts}
        day={day}
        extra={noCalls ? <p className={styles.warnLine}>{words.consent.noCalls}</p> : undefined}
        actions={
          canWrite ? (
            <>
              {consentButtons("Sms", texts, phone.number, shown, phone.id)}
              <Button
                variant="link"
                onClick={() => {
                  setOpen({ kind: "remove", point: "phone", pointId: phone.id, shown, primary: phone.isPrimary });
                }}
              >
                {words.points.remove}
              </Button>
            </>
          ) : undefined
        }
      />
    );
  };

  const emailRow = (email: CustomerEmailView) => {
    const consent = latest(email.consents, "Email");
    return (
      <PointRow
        id={email.id}
        shown={email.address}
        label={words.labels[email.label]}
        primary={email.isPrimary}
        channel="Email"
        consent={consent}
        day={day}
        extra={email.undeliverableAt === null ? undefined : <p className={styles.warnLine}>{words.consent.bounced(day(email.undeliverableAt))}</p>}
        actions={
          canWrite ? (
            <>
              {consentButtons("Email", consent, email.address, email.address, email.id)}
              {email.undeliverableAt !== null && (
                <Button
                  variant="link"
                  onClick={() => {
                    setOpen({ kind: "clearBounce", pointId: email.id, shown: email.address });
                  }}
                >
                  {words.points.clearBounce}
                </Button>
              )}
              <Button
                variant="link"
                onClick={() => {
                  setOpen({ kind: "remove", point: "email", pointId: email.id, shown: email.address, primary: email.isPrimary });
                }}
              >
                {words.points.remove}
              </Button>
            </>
          ) : undefined
        }
      />
    );
  };

  const addButton = (point: "email" | "phone") =>
    canWrite ? (
      <Button
        variant="secondary"
        data-add={point}
        onClick={() => {
          setOpen({ kind: "add", point });
        }}
      >
        {point === "phone" ? words.points.addPhone : words.points.addEmail}
      </Button>
    ) : undefined;

  const store = customer.primaryRooftopId === null ? words.profile.noValue : storeName(customer.primaryRooftopId);
  const person = [customer.firstName, customer.lastName].filter((part) => part !== null && part.trim() !== "").join(" ");
  const nameOrNobody = (name: string | null) => name ?? words.records.nobody;

  return (
    <div className={styles.details}>
      <Card title={words.points.phones} action={addButton("phone")}>
        {customer.phones.length === 0 ? (
          <p className={styles.note}>{words.points.none.phones}</p>
        ) : (
          <Rows items={customer.phones} rowKey={(p) => p.id} row={phoneRow} />
        )}
      </Card>
      <Card title={words.points.emails} action={addButton("email")}>
        {customer.emails.length === 0 ? (
          <p className={styles.note}>{words.points.none.emails}</p>
        ) : (
          <Rows items={customer.emails} rowKey={(e) => e.id} row={emailRow} />
        )}
      </Card>
      <Card
        title={words.profile.title}
        action={
          canWrite ? (
            <Button
              variant="secondary"
              onClick={() => {
                setOpen({ kind: "profile" });
              }}
            >
              {words.profile.edit}
            </Button>
          ) : undefined
        }
      >
        <dl className={styles.facts}>
          <dt>{words.profile.type}</dt>
          <dd>{words.type[customer.type]}</dd>
          {customer.type === "Business" && (
            <>
              <dt>{words.profile.company}</dt>
              <dd>{customerDisplayName(customer)}</dd>
            </>
          )}
          <dt>{words.profile.name}</dt>
          <dd>{person === "" ? words.profile.noValue : person}</dd>
          <dt>{words.profile.preferredContact}</dt>
          <dd>{words.contactChoice[customer.preferredContactMethod ?? "none"]}</dd>
          {customer.preferredLanguage !== null && (
            <>
              <dt>{words.profile.preferredLanguage}</dt>
              <dd>{customer.preferredLanguage}</dd>
            </>
          )}
          <dt>{words.profile.stage}</dt>
          <dd>{words.stage[customer.lifecycleStage]}</dd>
          <dt>{words.profile.primaryStore}</dt>
          <dd>{store}</dd>
          <dt>{words.profile.added}</dt>
          <dd>{day(customer.createdAt)}</dd>
        </dl>
      </Card>
      {canAnywhere("lead.read") && (
        <Card title={words.records.leads}>
          <Rows
            items={customer.leads}
            rowKey={(l) => l.id}
            row={(lead) => (
              <>
                <Link to={paths.crm.lead(lead.id)} className={styles.point}>
                  {words.records.lead(words.leadType[lead.type], words.leadStatus[lead.status])}
                </Link>
                <span>{words.records.leadLine(storeName(lead.rooftopId), day(lead.receivedAt), nameOrNobody(lead.assignedUserDisplayName))}</span>
              </>
            )}
          />
        </Card>
      )}
      {canAnywhere("lead.read") && (
        <Card title={words.records.opportunities}>
          <Rows
            items={customer.opportunities}
            rowKey={(o) => o.id}
            row={(opportunity) => (
              <>
                <span className={styles.point}>{words.opportunityStage[opportunity.stage]}</span>
                <span>
                  {words.records.opportunityLine(storeName(opportunity.rooftopId), nameOrNobody(opportunity.salespersonDisplayName))}
                  {opportunity.expectedCloseDate !== null && `, ${words.records.closes(formatDay(opportunity.expectedCloseDate))}`}
                </span>
                {opportunity.leadId !== null && <Link to={paths.crm.lead(opportunity.leadId)}>{words.records.openLead}</Link>}
              </>
            )}
          />
        </Card>
      )}
      <Card title={words.records.vehicles}>
        <Rows
          items={customer.vehicles}
          rowKey={(v) => v.id}
          row={(vehicle) => (
            <>
              <span className={styles.point}>{[String(vehicle.year), vehicle.make, vehicle.model, vehicle.trim].filter((part) => part !== null && part !== "").join(" ")}</span>
              <span>
                {words.relationship[vehicle.relationship]}
                {vehicle.vin !== null && `, ${words.records.vin(vehicle.vin)}`}
              </span>
            </>
          )}
        />
      </Card>
      {canAnywhere("deal.read") && (
        <Card title={words.records.deals}>
          <Rows
            items={customer.deals}
            rowKey={(d) => d.id}
            row={(deal) => (
              <>
                <span className={styles.point}>{words.records.deal(deal.dealNumber)}</span>
                <span>{[words.dealType[deal.type], words.dealStatus[deal.status], words.dealRole[deal.role]].join(", ")}</span>
                <span className={styles.muted}>{`${storeName(deal.rooftopId)}, ${words.records.created(day(deal.createdAt))}`}</span>
              </>
            )}
          />
        </Card>
      )}
      {canAnywhere("ro.read") && (
        <Card title={words.records.repairOrders}>
          <Rows
            items={customer.repairOrders}
            rowKey={(r) => r.id}
            row={(order) => (
              <>
                <span className={styles.point}>{words.records.repairOrder(order.roNumber)}</span>
                <span>{words.roStatus[order.status]}</span>
                <span className={styles.muted}>
                  {[storeName(order.rooftopId), words.records.opened(day(order.openedAt)), ...(order.closedAt === null ? [] : [words.records.closed(day(order.closedAt))])].join(", ")}
                </span>
              </>
            )}
          />
        </Card>
      )}

      {open?.kind === "consent" && (
        <ConsentDialog customerId={customer.id} channel={open.channel} status={open.status} contactPoint={open.point} shown={open.shown} onClose={close} returnFocusTo={focusPoint(open.pointId)} />
      )}
      {open?.kind === "add" && <AddPointDialog customerId={customer.id} point={open.point} onClose={close} />}
      {open?.kind === "remove" && (
        <RemovePointDialog customerId={customer.id} point={open.point} pointId={open.pointId} shown={open.shown} primary={open.primary} onClose={close} returnFocusTo={focusSection(open.point)} />
      )}
      {open?.kind === "clearBounce" && <ClearBounceDialog customerId={customer.id} pointId={open.pointId} onClose={close} returnFocusTo={focusPoint(open.pointId)} />}
      {open?.kind === "profile" && <ProfileDialog read={read} onReload={onReload} onClose={close} />}
    </div>
  );
}
