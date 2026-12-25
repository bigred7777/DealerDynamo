import { useState } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Pill } from "../../../ui";
import { CrmPageHeader } from "../area/CrmPageHeader";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome } from "../crmProblems";
import { useReadAgain } from "../readAgain";
import { CustomerVisitAction } from "../showroom/CustomerVisitAction";
import { etagOf, type CustomerRead } from "./customerQueries";
import { customerDisplayName, customerWords } from "./customerWords";
import { useUpdateCustomer } from "./customerWrites";
import styles from "./customers.module.css";

const words = customerWords.header;

interface Refusal {
  stale: boolean;
  /** The answer did not say whether the mark was cleared (final review B Minor 3). */
  unclear?: boolean | undefined;
  line: string;
}

/**
 * The customer page's header (design 5.2 screen 6): the name as the h1 (the document title stays "Customer"), the stage, the preferred
 * way to reach them, the primary store, and the "Possible duplicate" mark. A person with `customer.write` at some store can clear the
 * mark ("Not a duplicate", a profile change with If-Match); someone else's change since the page was read is said, with Reload, and
 * nothing is sent again by itself. An answer that leaves it unknown whether the mark was cleared says so and reads the customer again.
 * Whoever works leads at the selected store can log a showroom visit for the customer (`CustomerVisitAction`).
 * After Reload focus goes to the page's h1 (the Reload button goes with its banner).
 */
export function CustomerHeader({ read, onReload }: { read: CustomerRead; onReload: () => void }) {
  const { me, canAnywhere, store: selected } = useCrmArea();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const update = useUpdateCustomer();
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const { customer } = read;

  const store =
    customer.primaryRooftopId === null
      ? undefined
      : (me.rooftops.find((s) => s.rooftopId.toLowerCase() === customer.primaryRooftopId?.toLowerCase())?.name ?? null);

  const notDuplicate = () =>
    runOnce(async () => {
      setRefusal(undefined);
      try {
        await update.mutateAsync({ id: customer.id, etag: etagOf(read), patch: { possibleDuplicate: false } });
        // The button is gone with the mark: focus the page's h1 (focusable by script), not the document body.
        document.querySelector<HTMLElement>("main h1")?.focus();
      } catch (error) {
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          setRefusal({ stale: true, line: words.staleNext });
          return;
        }
        if (isUnclearOutcome(error)) {
          // It may have been cleared: the customer is read again, and the words say we could not tell. If it was, the re-read takes
          // away the button just pressed, so the page's h1 takes focus first (final re-review m1).
          document.querySelector<HTMLElement>("main h1")?.focus();
          const answered = await again.record(crmKeys.customer(customer.id));
          setRefusal({ stale: false, unclear: true, line: answered ? words.unclear.next : words.unclear.notRead });
          return;
        }
        if (error instanceof ApiError && error.status === 403) void auth.refresh();
        setRefusal({ stale: false, line: crmErrorMessage(error) });
      }
    });

  return (
    <>
      <CrmPageHeader
        title={customerDisplayName(customer)}
        documentTitle={customerWords.page.documentTitle}
        className={styles.header}
        actions={
          <>
            {customer.possibleDuplicate && canAnywhere("customer.write") && (
              <Button variant="secondary" busy={update.isPending || again.reading} onClick={() => void notDuplicate()}>
                {words.notDuplicate}
              </Button>
            )}
            {/* The page acts for the selected store, as its composer does. */}
            <CustomerVisitAction store={selected} customer={{ id: customer.id, name: customerDisplayName(customer) }} />
          </>
        }
      >
        <p className={styles.headerLine}>
          <span>{customerWords.stage[customer.lifecycleStage]}</span>
          {customer.preferredContactMethod !== null && <span>{customerWords.prefers[customer.preferredContactMethod]}</span>}
          {store !== undefined && <span>{store === null ? words.otherStore : words.primaryStore(store)}</span>}
          {customer.possibleDuplicate && <Pill tone="warn">{customerWords.list.duplicate}</Pill>}
        </p>
      </CrmPageHeader>
      {refusal !== undefined && (
        <Banner
          tone="bad"
          title={refusal.stale ? words.stale : refusal.unclear === true ? words.unclear.title : words.notSaved}
          action={
            refusal.stale
              ? {
                  label: words.reload,
                  onClick: () => {
                    // The button goes with its banner: the page's h1 takes focus first (final review B Minor 2).
                    document.querySelector<HTMLElement>("main h1")?.focus();
                    setRefusal(undefined);
                    onReload();
                  },
                }
              : undefined
          }
        >
          <p>{refusal.line}</p>
        </Banner>
      )}
    </>
  );
}
