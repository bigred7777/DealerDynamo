import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { Link } from "react-router";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { paths } from "../../../app/paths";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog, Pill, useToast, type Tone } from "../../../ui";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { LeadDetail } from "../crmTypes";
import { useReadAgain } from "../readAgain";
import { CloseLeadDialog, CloseOpportunityDialog } from "./CloseLeadDialog";
import { readLead } from "./leadQueries";
import { leadNotRead } from "./leadRefusals";
import { leadTransitions, type LeadStatus } from "./leadTransitions";
import { useChangeLeadStatus, type OpportunityOutcome } from "./leadWrites";
import { leadWords } from "./leadWords";
import styles from "./LeadPage.module.css";

const words = leadWords;
const tone: Record<LeadStatus, Tone> = { New: "info", Working: "info", Converted: "good", Duplicate: "neutral", Bad: "neutral", Lost: "neutral" };

interface Refusal {
  title: string;
  line?: string | undefined;
  stale?: boolean | undefined;
  final?: boolean | undefined;
}

export interface LeadStatusControlProps {
  lead: LeadDetail;
  /** `lead.write` at the lead's store. */
  canWork: boolean;
  /**
   * The lead's opportunity as far as the page knows it: undefined when it has none; `known: false` when the person cannot read the
   * customer (closing would also close an opportunity this page cannot see, so it is not offered).
   */
  opportunity: { known: true; id: string; open: boolean; sold: boolean } | { known: true; id: undefined } | { known: false };
}

/** `answered`: whether the lead was read again after an unclear outcome; only then is it said. */
function refusalOf(error: unknown, answered: boolean): Refusal {
  if (isStaleWrite(error)) return { title: words.stale, line: words.staleAction, stale: true };
  if (error instanceof ApiError && error.status === 428) return { title: error.message, stale: true };
  if (isUnclearOutcome(error)) return { title: words.unclear.status, line: answered ? words.unclear.next : words.unclear.notRead };
  if (error instanceof ApiError && error.status === 404) return { title: words.gone };
  return { title: words.notSaved, line: crmErrorMessage(error) };
}

/**
 * The lead's status (design 5.2 screen 3) and the moves the server allows from it, for a person with `lead.write` at the lead's
 * store: Mark as working (from New; "Work this lead after all" from Duplicate), Mark as converted (asks first: it cannot be undone),
 * Close this lead (lost or bad, with its open opportunity). A lead whose opportunity is sold offers only Mark as converted. A lead
 * closed while its opportunity stayed open (the second change failed, or was never made) says so, from the data, with "Close the
 * opportunity". Every change sends the version read; someone else's change first is said, with Reload. Focus goes to the Status heading
 * after a change (its buttons change), or to "Close the opportunity" when that is what is left to do.
 */
export function LeadStatusControl({ lead, canWork, opportunity }: LeadStatusControlProps) {
  const change = useChangeLeadStatus();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  const headingId = useId();
  const helpId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const halfRef = useRef<HTMLButtonElement>(null);
  const convertRef = useRef<HTMLButtonElement>(null);
  const workRef = useRef<HTMLButtonElement>(null);
  // Set when a close found the opportunity sold meanwhile (Task 13 review m6): said until the page is left.
  const [soldMeanwhile, setSoldMeanwhile] = useState(false);
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [open, setOpen] = useState<"converted" | "close" | "opportunity" | undefined>(undefined);
  // The reason typed when the lead was closed, in memory only, for "Close the opportunity" (never stored, never in the address).
  const [reason, setReason] = useState("");
  // Where focus goes once the page shows the change (its buttons change): the Status heading, or "Close the opportunity".
  const pendingFocus = useRef<"heading" | "half" | "action" | undefined>(undefined);

  const moves = canWork ? leadTransitions(lead.status) : [];
  const sold = opportunity.known && opportunity.id !== undefined && opportunity.sold;
  const offerWorking = moves.includes("Working") && !sold;
  const offerConverted = moves.includes("Converted");
  const offerClose = moves.includes("Lost") && opportunity.known && !sold;
  const half = (lead.status === "Lost" || lead.status === "Bad") && opportunity.known && opportunity.id !== undefined && opportunity.open;

  // The version a Reload read: focus waits until the page shows it (the cache's update can render after the Banner goes).
  const reloadedVersion = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (pendingFocus.current === "action" && lead.rowVersion !== reloadedVersion.current) return;
    // "action": after a Reload, the button that was pressed if it is still offered, else the heading (Task 13 review m2).
    const target =
      pendingFocus.current === "half"
        ? halfRef.current
        : pendingFocus.current === "heading"
          ? headingRef.current
          : pendingFocus.current === "action"
            ? (workRef.current ?? headingRef.current)
            : null;
    if (target === null) return;
    pendingFocus.current = undefined;
    target.focus();
  });

  const reload = () =>
    runOnce(async () => {
      try {
        const fresh = await readLead(lead.id);
        queryClient.setQueryData(crmKeys.lead(lead.id), fresh);
        void queryClient.invalidateQueries({ queryKey: crmKeys.customer(lead.customerId) });
        reloadedVersion.current = fresh.rowVersion;
        pendingFocus.current = "action";
        setRefusal(undefined);
      } catch (error) {
        setRefusal(leadNotRead(error));
      }
    });

  /** Mark as working: at once (it is the next step, and the server allows nothing back, but nothing is lost by it). */
  const work = () =>
    void runOnce(async () => {
      setRefusal(undefined);
      try {
        await change.mutateAsync({ lead, status: "Working" });
        change.reset();
        toast.show(words.done.Working);
        pendingFocus.current = "heading";
        headingRef.current?.focus();
      } catch (error) {
        change.reset();
        if (isSessionEnded(error)) return;
        if (error instanceof ApiError && error.status === 409) {
          void queryClient.invalidateQueries({ queryKey: crmKeys.lead(lead.id) });
          setRefusal({ title: words.statusMoved });
          return;
        }
        if (error instanceof ApiError && error.status === 404) void queryClient.invalidateQueries({ queryKey: crmKeys.lead(lead.id) });
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal(refusalOf(error, isUnclearOutcome(error) && (await again.record(crmKeys.lead(lead.id)))));
      }
    });

  // Set when a close left the opportunity open: focus then goes to "Close the opportunity", the one thing left to do.
  const wantHalf = useRef(false);
  const afterClose = (outcome: OpportunityOutcome, typed: string) => {
    setReason(typed);
    setSoldMeanwhile(outcome === "sold");
    wantHalf.current = outcome === "failed" || outcome === "unclear";
    if (wantHalf.current) pendingFocus.current = "half";
  };

  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.subheading}>
        {words.status}
      </h3>
      <p className={styles.line}>
        <Pill tone={tone[lead.status]}>{words.statusName[lead.status]}</Pill>
      </p>
      {lead.status === "Duplicate" && (
        <p className={styles.line}>
          {words.duplicateOf}{" "}
          {lead.duplicateOfLeadId !== null && <Link to={paths.crm.lead(lead.duplicateOfLeadId)}>{words.openEarlier}</Link>}
        </p>
      )}
      {open === undefined && refusal !== undefined && (
        <Banner tone="bad" title={refusal.title} action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}>
          {refusal.line !== undefined && <p>{refusal.line}</p>}
        </Banner>
      )}
      {soldMeanwhile && (
        <Banner tone="warn" title={words.soldMeanwhile.title}>
          <p>{words.soldMeanwhile.line}</p>
        </Banner>
      )}
      {half && (
        <Banner tone="warn" title={words.half.title}>
          <p>{words.half.line}</p>
          {canWork && (
            <Button
              ref={halfRef}
              variant="secondary"
              onClick={() => {
                setOpen("opportunity");
              }}
            >
              {words.half.action}
            </Button>
          )}
        </Banner>
      )}
      {(offerWorking || offerConverted || offerClose) && (
        <div className={styles.actions}>
          {offerWorking && (
            <span className={styles.withHelp}>
              <Button ref={workRef} variant="secondary" busy={change.isPending || again.reading} aria-describedby={lead.status === "Duplicate" ? helpId : undefined} onClick={work}>
                {lead.status === "Duplicate" ? words.workAfterAll : words.markWorking}
              </Button>
              {lead.status === "Duplicate" && (
                <span id={helpId} className={styles.muted}>
                  {words.duplicateHelp}
                </span>
              )}
            </span>
          )}
          {offerConverted && (
            <span className={styles.withHelp}>
              <Button
                ref={convertRef}
                variant="secondary"
                aria-describedby={helpId}
                onClick={() => {
                  setRefusal(undefined);
                  setOpen("converted");
                }}
              >
                {words.markConverted}
              </Button>
              <span id={helpId} className={styles.muted}>
                {words.convertedHelp}
              </span>
            </span>
          )}
          {offerClose && (
            <Button
              variant="danger"
              onClick={() => {
                setRefusal(undefined);
                setOpen("close");
              }}
            >
              {words.closeLead}
            </Button>
          )}
        </div>
      )}
      {open === "converted" && (
        <ConvertedDialog
          lead={lead}
          opportunity={!opportunity.known || opportunity.id === undefined ? "none" : opportunity.sold ? "sold" : "open"}
          onClose={(done) => {
            setOpen(undefined);
            if (done) pendingFocus.current = "heading";
          }}
          returnFocusTo={() => (convertRef.current?.isConnected === true ? convertRef.current : headingRef.current)}
        />
      )}
      {open === "close" && (
        <CloseLeadDialog
          lead={lead}
          opportunityId={opportunity.known && opportunity.id !== undefined && opportunity.open ? opportunity.id : undefined}
          onClosed={afterClose}
          onUnclear={setReason}
          onClose={() => {
            setOpen(undefined);
          }}
          returnFocusTo={() => {
            const half = wantHalf.current && halfRef.current?.isConnected === true;
            wantHalf.current = false;
            return half ? halfRef.current : headingRef.current;
          }}
        />
      )}
      {open === "opportunity" && opportunity.known && opportunity.id !== undefined && (
        <CloseOpportunityDialog
          lead={lead}
          opportunityId={opportunity.id}
          reason={reason}
          onClose={() => {
            setOpen(undefined);
          }}
          returnFocusTo={() => (halfRef.current?.isConnected === true ? halfRef.current : headingRef.current)}
        />
      )}
    </section>
  );
}

/** "Mark this lead converted?": it cannot be undone; the opportunity stays open until the deal is booked. Keeps the version it opened with. */
function ConvertedDialog({
  lead: opened,
  opportunity,
  onClose,
  returnFocusTo,
}: {
  lead: LeadDetail;
  /** What the sentence about the opportunity says (Task 13 review m3): open, already sold, or nothing (none, or not known here). */
  opportunity: "open" | "sold" | "none";
  onClose: (done: boolean) => void;
  returnFocusTo: () => HTMLElement | null | undefined;
}) {
  const change = useChangeLeadStatus();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  // The copy the next save is made from: what was opened, then what a Reload read (its version is sent; B-I1 compares the rest).
  const [basis, setBasis] = useState(opened);
  const [refusal, setRefusal] = useState<Refusal | undefined>(undefined);
  const [reloading, setReloading] = useState(false);

  const readAgain = async () => {
    setReloading(true);
    try {
      const fresh = await readLead(opened.id);
      queryClient.setQueryData(crmKeys.lead(opened.id), fresh);
      setBasis(fresh);
      setRefusal(fresh.status === "Working" ? undefined : { title: words.statusMoved, final: true });
    } catch (error) {
      setRefusal(leadNotRead(error));
    } finally {
      setReloading(false);
    }
  };

  const yes = () =>
    void runOnce(async () => {
      setRefusal(undefined);
      try {
        await change.mutateAsync({ lead: basis, status: "Converted" });
        change.reset();
        toast.show(words.done.Converted);
        onClose(true);
      } catch (error) {
        change.reset();
        if (isSessionEnded(error)) return;
        if (error instanceof ApiError && error.status === 409) {
          await readAgain();
          return;
        }
        if (error instanceof ApiError && error.status === 404) void queryClient.invalidateQueries({ queryKey: crmKeys.lead(opened.id) });
        if (mayBeAccessChange(error)) void auth.refresh();
        const said = refusalOf(error, isUnclearOutcome(error) && (await again.record(crmKeys.lead(opened.id))));
        setRefusal(said.stale === true ? { ...said, line: words.staleNext } : said);
      }
    });

  const saving = change.isPending || again.reading;
  const busy = saving || reloading;
  const final = refusal?.final === true;
  return (
    <Dialog
      title={words.converted.title}
      description={
        opportunity === "none"
          ? words.converted.text
          : `${words.converted.text} ${opportunity === "sold" ? words.converted.opportunitySold : words.converted.opportunityOpen}`
      }
      onClose={() => {
        onClose(false);
      }}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button
            variant="secondary"
            aria-disabled={busy ? true : undefined}
            onClick={() => {
              onClose(false);
            }}
          >
            {words.converted.keep}
          </Button>
          {!final && (
            <Button variant="primary" busy={saving} onClick={yes}>
              {words.converted.yes}
            </Button>
          )}
        </>
      }
    >
      {refusal !== undefined && (
        <Banner
          tone={final ? "warn" : "bad"}
          title={refusal.title}
          action={refusal.stale === true ? { label: words.reload, onClick: () => void runOnce(readAgain) } : undefined}
        >
          {refusal.line !== undefined && <p>{refusal.line}</p>}
        </Banner>
      )}
    </Dialog>
  );
}
