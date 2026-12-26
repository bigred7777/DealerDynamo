import { useQueryClient } from "@tanstack/react-query";
import { useId, useRef, useState, type SubmitEvent } from "react";
import { ApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, DateInput, Dialog, Field, TextArea, TextInput, TimeInput, useToast } from "../../../ui";
import { useCrmArea } from "../area/useCrmArea";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome, mayBeAccessChange } from "../crmProblems";
import { formatDayLong, formatTimeOfDay, storeDayAndTime, zoneName } from "../crmTime";
import { useKnownOpenVisits } from "../showroom/showroomQueries";
import { visitThatStops } from "../showroom/walkInRules";
import { useLogActivity, type LogKind } from "./activityWrites";
import { checkLog, type LogField, type LogInput } from "./workForms";
import { useWorkspace } from "./workspaceContext";
import { workspaceWords } from "./workspaceWords";
import styles from "./Work.module.css";

const words = workspaceWords.log;

export interface LogActivityDialogProps {
  kind: LogKind;
  customerId: string;
  /** The lead it goes on (the acting lead, with `lead.write` at its store); undefined: the customer alone (`customer.write`). */
  leadId: string | undefined;
  /** The store acted for, and its name. */
  storeId: string;
  storeName: string;
  /** The acting store's zone: "Earlier" is a day and time on its clock. */
  zone: string;
  onClose: () => void;
}

const titles: Record<LogKind, string> = { Call: words.call, Note: words.note, Visit: words.visit };

/**
 * Logs a call, note or visit (design 5.3 "Log what happened"). It says where it goes (the acting lead, or the customer's record), when
 * it happened (just now, or a day and time on the store's clock, never in the future) and, for a call, who called and what came of it.
 * What was typed is kept through any refusal and never logged, stored, put in an address or announced.
 */
export function LogActivityDialog({ kind, customerId, leadId, storeId, storeName, zone, onClose }: LogActivityDialogProps) {
  const { me, now, viewerZone, can } = useCrmArea();
  const openVisits = useKnownOpenVisits(storeId);
  const log = useLogActivity();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const [values, setValues] = useState<Omit<LogInput, "kind">>(() => {
    const at = storeDayAndTime(now().toISOString(), zone);
    return { direction: "Outbound", outcome: "", minutes: "", body: "", when: "now", day: at?.day ?? "", time: at?.time ?? "" };
  });
  const [errors, setErrors] = useState<Partial<Record<LogField, string>>>({});
  const [refusal, setRefusal] = useState<{ title: string; line: string } | undefined>(undefined);
  const outcomeRef = useRef<HTMLInputElement>(null);
  const minutesRef = useRef<HTMLInputElement>(null);
  const bodyRef = useRef<HTMLTextAreaElement>(null);
  const dayRef = useRef<HTMLInputElement>(null);
  const timeRef = useRef<HTMLInputElement>(null);
  const set = <K extends keyof typeof values>(key: K, value: (typeof values)[K]) => {
    setValues((current) => ({ ...current, [key]: value }));
  };
  const focusFirst = (found: Partial<Record<LogField, string>>) => {
    const first = (["outcome", "minutes", "body", "day", "time"] as const).find((field) => found[field] !== undefined);
    const target = { outcome: outcomeRef, minutes: minutesRef, body: bodyRef, day: dayRef, time: timeRef }[first ?? "outcome"];
    if (first !== undefined) target.current?.focus();
  };

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    void runOnce(async () => {
      const checked = checkLog({ kind, ...values }, now(), zone);
      if (!checked.ok) {
        setErrors(checked.errors);
        focusFirst(checked.errors);
        return;
      }
      setErrors({});
      setRefusal(undefined);
      try {
        await log.mutateAsync({ kind, customerId, leadId, storeId, ...checked.value });
        log.reset();
        toast.show(words.done[kind]);
        onClose();
      } catch (error) {
        log.reset();
        if (isSessionEnded(error)) return;
        if (isUnclearOutcome(error)) {
          // It may have been saved: the history is read again so the person can see.
          void queryClient.invalidateQueries({ queryKey: crmKeys.timeline(customerId) });
          setRefusal({ title: words.unclear.title, line: words.unclear.next });
          return;
        }
        if (error instanceof ApiError && error.status === 400 && error.fieldErrors !== undefined) {
          const found: Partial<Record<LogField, string>> = {};
          if ("occurredAt" in error.fieldErrors) found.time = words.future;
          if ("outcome" in error.fieldErrors) found.outcome = words.outcomeTooLong;
          if ("durationSeconds" in error.fieldErrors) found.minutes = words.wholeMinutes;
          if ("body" in error.fieldErrors) found.body = words.textTooLong;
          if ("occurredAt" in error.fieldErrors) set("when", "earlier");
          setErrors(found);
          if (Object.keys(found).length > 0) {
            focusFirst(found);
            return;
          }
        }
        if (mayBeAccessChange(error)) void auth.refresh();
        setRefusal({ title: words.notSaved, line: crmErrorMessage(error) });
      }
    });
  };

  const echoTime = values.time === "" ? "" : zone === viewerZone ? formatTimeOfDay(values.time) : workspaceWords.tasks.zoneEcho(formatTimeOfDay(values.time), zoneName(zone));
  const busy = log.isPending;
  const about = [leadId === undefined ? words.toCustomer : words.toLead(storeName)];
  if (kind === "Visit") {
    about.push(words.visitOnly);
    // The rule of the control itself (`CustomerVisitAction`): a button, or a link while the customer is in the showroom.
    const store = me.rooftops.find((s) => s.rooftopId.toLowerCase() === storeId.toLowerCase());
    if (store !== undefined && can("lead.read", storeId) && can("lead.write", storeId)) {
      about.push(visitThatStops(openVisits, customerId, store.timeZone, now()) === undefined ? words.visitInstead : words.visitHere);
    }
  }

  return (
    <Dialog
      title={titles[kind]}
      description={about.join(" ")}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {words.cancel}
          </Button>
          <Button variant="primary" type="submit" form={formId} busy={busy}>
            {words.save[kind]}
          </Button>
        </>
      }
    >
      <form id={formId} className={styles.form} noValidate onSubmit={submit}>
        {refusal !== undefined && (
          <Banner tone="bad" title={refusal.title}>
            <p>{refusal.line}</p>
          </Banner>
        )}
        {kind === "Call" && (
          <>
            <fieldset className={styles.choices}>
              <legend className={styles.legend}>{words.direction}</legend>
              {(["Outbound", "Inbound"] as const).map((direction) => (
                <label key={direction} className={styles.choice}>
                  <input
                    type="radio"
                    name={`${formId}-direction`}
                    checked={values.direction === direction}
                    onChange={() => {
                      set("direction", direction);
                    }}
                  />
                  {direction === "Outbound" ? words.outbound : words.inbound}
                </label>
              ))}
            </fieldset>
            <Field label={words.outcome} help={words.outcomeHelp} error={errors.outcome}>
              <TextInput
                ref={outcomeRef}
                value={values.outcome}
                autoComplete="off"
                onChange={(event) => {
                  set("outcome", event.target.value);
                }}
              />
            </Field>
            <Field label={words.minutes} error={errors.minutes}>
              <TextInput
                ref={minutesRef}
                inputMode="numeric"
                value={values.minutes}
                autoComplete="off"
                onChange={(event) => {
                  set("minutes", event.target.value);
                }}
              />
            </Field>
          </>
        )}
        <Field label={kind === "Note" ? words.noteText : words.notes} error={errors.body} required={kind === "Note"}>
          <TextArea
            ref={bodyRef}
            rows={4}
            value={values.body}
            onChange={(event) => {
              set("body", event.target.value);
            }}
          />
        </Field>
        <CharacterCount value={values.body} max={10_000} />
        <fieldset className={styles.choices}>
          <legend className={styles.legend}>{words.when}</legend>
          {(["now", "earlier"] as const).map((when) => (
            <label key={when} className={styles.choice}>
              <input
                type="radio"
                name={`${formId}-when`}
                checked={values.when === when}
                onChange={() => {
                  set("when", when);
                }}
              />
              {when === "now" ? words.justNow : words.earlier}
            </label>
          ))}
        </fieldset>
        {values.when === "earlier" && (
          <div className={styles.pair}>
            <Field label={words.day} error={errors.day} required>
              <DateInput
                ref={dayRef}
                value={values.day}
                echo={formatDayLong(values.day)}
                onChange={(event) => {
                  set("day", event.target.value);
                }}
              />
            </Field>
            <Field label={words.time} error={errors.time} required>
              <TimeInput
                ref={timeRef}
                value={values.time}
                echo={echoTime}
                onChange={(event) => {
                  set("time", event.target.value);
                }}
              />
            </Field>
          </div>
        )}
      </form>
    </Dialog>
  );
}

/**
 * "Log a call", "Add a note" and "Log a visit" (design 5.3), in the History tab. They go on the acting lead when the person may write
 * leads at the acting store and the customer has an open lead there; else on the customer's record when the person may edit
 * customers; else there is nothing to log and no button shows.
 */
export function LogButtons() {
  const ws = useWorkspace();
  const [open, setOpen] = useState<LogKind | undefined>(undefined);
  const leadId = ws.canWrite ? ws.actingLeadId : undefined;
  if (leadId === undefined && !ws.canLogForCustomer) return null;
  return (
    <div role="group" aria-label={workspaceWords.log.group} className={styles.logActions}>
      {(["Call", "Note", "Visit"] as const).map((kind) => (
        <Button
          key={kind}
          variant="secondary"
          onClick={() => {
            setOpen(kind);
          }}
        >
          {titles[kind]}
        </Button>
      ))}
      {open !== undefined && (
        <LogActivityDialog
          kind={open}
          customerId={ws.customer.id}
          leadId={leadId}
          storeId={ws.actingStoreId}
          storeName={ws.actingStoreName}
          zone={ws.zone}
          onClose={() => {
            setOpen(undefined);
          }}
        />
      )}
    </div>
  );
}
