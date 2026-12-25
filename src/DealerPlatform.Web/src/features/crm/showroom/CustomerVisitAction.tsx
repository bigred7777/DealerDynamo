import { useQueryClient } from "@tanstack/react-query";
import { useLayoutEffect, useRef, useState, type RefObject } from "react";
import { Link, useNavigate } from "react-router";
import { paths } from "../../../app/paths";
import { Button } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import type { MeRooftop } from "../crmTypes";
import styles from "./CustomerVisitAction.module.css";
import { LogWalkInDialog } from "./LogWalkInDialog";
import { useAccessCheck, useOpenVisits } from "./showroomQueries";
import { showroomWords } from "./showroomWords";
import type { ChosenCustomer } from "./WalkInCustomer";
import { useTickingNow } from "./useTickingNow";
import { visitThatStops } from "./walkInRules";

const words = showroomWords.fromCustomer;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const heading = () => document.querySelector<HTMLElement>("main h1[tabindex]");
const controlIn = (holder: HTMLElement | null) => holder?.querySelector<HTMLElement>("a, button") ?? null;

interface ControlProps {
  store: MeRooftop;
  customerId: string;
  /** When the list on screen was read, if the visit was logged since and the list could not be read again: it is here all the same. */
  loggedSince: number | undefined;
  holder: RefObject<HTMLSpanElement | null>;
  onLog: () => void;
  onFollow: () => void;
}

/** The button, or the link when the customer is in the showroom. Rendered only for people who may log a visit there, so it alone reads. */
function Control({ store, customerId, loggedSince, holder, onLog, onFollow }: ControlProps) {
  const now = useTickingNow(useCrmArea().now);
  const open = useOpenVisits(store.rooftopId, useAccessCheck(), false);
  // One left open on an earlier day does not count: they came back, and that is a new visit.
  const here = visitThatStops(open.data, customerId, store.timeZone, now) !== undefined || (loggedSince !== undefined && open.dataUpdatedAt <= loggedSince);

  // The button and the link are two elements: when one takes the other's place, or both go with the right, focus must not be lost.
  const focused = useRef(false);
  useLayoutEffect(() => {
    if (focused.current && document.activeElement === document.body) controlIn(holder.current)?.focus();
  }, [here, holder]);
  useLayoutEffect(
    () => () => {
      if (focused.current) heading()?.focus();
    },
    [],
  );

  return (
    // It only notes where the focus is; what can be pressed is the button or the link inside.
    // eslint-disable-next-line jsx-a11y/no-static-element-interactions
    <span
      ref={holder}
      className={styles.holder}
      onFocus={() => {
        focused.current = true;
      }}
      onBlur={(event) => {
        // The window losing focus blurs the control too, but it stays the page's active element.
        if (document.activeElement !== event.target) focused.current = false;
      }}
    >
      {here ? (
        <Link
          to={paths.crm.showroom}
          className={styles.link}
          onClick={(event) => {
            if (event.button === 0 && !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey) onFollow();
          }}
        >
          {words.here}
        </Link>
      ) : (
        <Button variant="secondary" onClick={onLog}>
          {words.log}
        </Button>
      )}
    </span>
  );
}

export interface CustomerVisitActionProps {
  /** The store acted for: the selected one on a customer page, the lead's own on a lead page. Undefined: not one of the person's. */
  store: MeRooftop | undefined;
  customer: ChosenCustomer;
}

/**
 * "Log a showroom visit" among a customer page's or lead page's actions (CRM showroom design 5.5), for people with `lead.read` and
 * `lead.write` at `store` (without `lead.read` the dialog's own reads are refused); nobody else sees it, and nothing is read for them. When
 * the customer has been in that store's showroom since earlier today it is a link to the Showroom page, which it opens at that store. Until the open visits answer,
 * and when they cannot be read, the visit can still be logged: the server refuses a second one, and the dialog says who has the customer.
 *
 * The dialog is held here, in the page's header, so neither a re-read, nor the control changing, nor a lost right
 * closes it. Another store does (the customer page's selector).
 */
export function CustomerVisitAction({ store, customer }: CustomerVisitActionProps) {
  const area = useCrmArea();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const holder = useRef<HTMLSpanElement>(null);
  /** The store the dialog is open for, as it was then: it outlives the store going from the person's. */
  const [loggingAt, setLoggingAt] = useState<MeRooftop | undefined>(undefined);
  if (loggingAt !== undefined && store !== undefined && !same(loggingAt.rooftopId, store.rooftopId)) setLoggingAt(undefined);
  const storeId = (store ?? loggingAt)?.rooftopId ?? "";
  const [logged, setLogged] = useState<{ storeId: string; readAt: number } | undefined>(undefined);

  /** Selects the visit's store, since the Showroom page shows the selected one. */
  const selectStore = () => {
    if (!same(area.store.rooftopId, storeId) && area.can("lead.read", storeId)) area.setStore(storeId);
  };

  return (
    <>
      {store !== undefined && area.can("lead.read", storeId) && area.can("lead.write", storeId) && (
        <Control
          key={storeId.toLowerCase()}
          store={store}
          customerId={customer.id}
          loggedSince={logged?.storeId === storeId ? logged.readAt : undefined}
          holder={holder}
          onLog={() => {
            setLoggingAt(store);
          }}
          onFollow={selectStore}
        />
      )}
      {loggingAt !== undefined && (
        <LogWalkInDialog
          store={loggingAt}
          customer={customer}
          onLogged={() => {
            setLogged({ storeId, readAt: queryClient.getQueryState(crmKeys.openVisits(storeId))?.dataUpdatedAt ?? 0 });
          }}
          onClose={(how) => {
            setLoggingAt(undefined);
            if (how.kind !== "shown") return;
            selectStore();
            void navigate(paths.crm.showroom);
          }}
          returnFocusTo={() => controlIn(holder.current) ?? heading()}
        />
      )}
    </>
  );
}
