import { useQueryClient } from "@tanstack/react-query";
import { useId, useRef, useState } from "react";
import { ApiError, isStaleWrite } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Field, Select, useToast } from "../../../ui";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import type { CustomerOpportunityView, OpportunityDetail } from "../crmTypes";
import { forwardStages, isOpenStage, type OpportunityStage } from "./leadTransitions";
import { useMoveStage } from "./leadWrites";
import { leadWords } from "./leadWords";
import styles from "./LeadPage.module.css";

const words = leadWords;

export interface StageControlProps {
  /** The lead's opportunity as the customer lists it; undefined when the lead has none (or the person cannot read the customer). */
  view: CustomerOpportunityView | undefined;
  /** Its own read (stage, lost reason and the version a move sends), when loaded. */
  detail: OpportunityDetail | undefined;
  /** `lead.write` at the lead's store and the lead still being worked (not Bad or Lost). */
  canMove: boolean;
  customerId: string;
}

/**
 * The lead's opportunity (design 5.2 screen 3): its stage in words (and a lost one's reason), then "Move forward to" the later open
 * stages for a person with `lead.write` at the lead's store; never back, never Sold (booking a deal sets it) or Lost (closing the lead
 * does). A move sends If-Match from the opportunity's own read; someone else's move first is said, with Reload.
 */
export function StageControl({ view, detail, canMove, customerId }: StageControlProps) {
  const move = useMoveStage();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const headingId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const selectRef = useRef<HTMLSelectElement>(null);
  const [chosen, setChosen] = useState<OpportunityStage | undefined>(undefined);
  const [refusal, setRefusal] = useState<{ title: string; line?: string | undefined; stale?: boolean | undefined } | undefined>(undefined);
  const stage = detail?.stage ?? view?.stage;
  const later = stage === undefined || !canMove ? [] : forwardStages(stage);
  const value = chosen !== undefined && later.includes(chosen) ? chosen : later[0];



  if (view === undefined) {
    return (
      <section aria-labelledby={headingId} className={styles.section}>
        <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.subheading}>
          {words.opportunity}
        </h3>
        <p className={styles.line}>{words.noOpportunity}</p>
      </section>
    );
  }

  const reload = () =>
    runOnce(async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: crmKeys.opportunity(view.id) }),
        queryClient.invalidateQueries({ queryKey: crmKeys.customer(customerId) }),
      ]);
      setRefusal(undefined);
    });

  const submit = () =>
    void runOnce(async () => {
      if (detail === undefined || value === undefined) return;
      setRefusal(undefined);
      try {
        await move.mutateAsync({ opportunity: detail, stage: value });
        move.reset();
        toast.show(words.moved(words.stageName[value]));
        setChosen(undefined);
        // The select while there is somewhere further to go (it stays), else the heading (the select and Move are gone).
        (forwardStages(value).length > 0 ? selectRef.current : headingRef.current)?.focus();
      } catch (error) {
        move.reset();
        if (isSessionEnded(error)) return;
        if (isStaleWrite(error) || (error instanceof ApiError && error.status === 428)) {
          setRefusal({ title: error instanceof ApiError && error.status === 428 ? error.message : words.stale, line: words.staleAction, stale: true });
          return;
        }
        void queryClient.invalidateQueries({ queryKey: crmKeys.opportunity(view.id) });
        if (error instanceof ApiError && error.status === 409) {
          setRefusal({ title: words.opportunityMoved });
          return;
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal(isUnclearOutcome(error) ? { title: words.unclear.stage, line: words.unclear.next } : { title: words.notSaved, line: crmErrorMessage(error) });
      }
    });

  return (
    <section aria-labelledby={headingId} className={styles.section}>
      <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.subheading}>
        {words.opportunity}
      </h3>
      <dl className={styles.facts}>
        <div className={styles.fact}>
          <dt>{words.stage}</dt>
          <dd>{stage === undefined ? "" : words.stageName[stage]}</dd>
        </div>
        {stage === "Lost" && detail?.lostReason != null && (
          <div className={styles.fact}>
            <dt>{words.lostReason}</dt>
            <dd dir="auto">{detail.lostReason}</dd>
          </div>
        )}
      </dl>
      {refusal !== undefined && (
        <Banner tone="bad" title={refusal.title} action={refusal.stale === true ? { label: words.reload, onClick: () => void reload() } : undefined}>
          {refusal.line !== undefined && <p>{refusal.line}</p>}
        </Banner>
      )}
      {value !== undefined && stage !== undefined && isOpenStage(stage) && (
        <div className={styles.move}>
          <Field label={words.moveTo} help={words.noBack}>
            <Select
              ref={selectRef}
              value={value}
              onChange={(event) => {
                setChosen(event.target.value as OpportunityStage);
              }}
            >
              {later.map((next) => (
                <option key={next} value={next}>
                  {words.stageName[next]}
                </option>
              ))}
            </Select>
          </Field>
          <Button variant="secondary" busy={move.isPending} aria-disabled={detail === undefined ? true : undefined} onClick={submit}>
            {words.move}
          </Button>
        </div>
      )}
    </section>
  );
}
