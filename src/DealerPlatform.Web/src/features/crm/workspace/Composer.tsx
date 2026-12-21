import { useIsFetching, useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Field, Select, TextArea, TextInput, useToast } from "../../../ui";
import { formatPhone } from "../../shared/phone";
import { crmKeys } from "../crmKeys";
import { mayBeAccessChange } from "../crmProblems";
import { formatStoreDate } from "../crmTime";
import type { SendingTemplate } from "../crmTypes";
import { ConsentDialog } from "../customers/ConsentDialog";
import type { CustomerRecord } from "../customers/customerQueries";
import { customerWords } from "../customers/customerWords";
import { emailBodyAsText, escapeEmailText } from "./emailText";
import { refusalFor } from "./sendRefusals";
import { useWorkspace, type Channel } from "./workspaceContext";
import { useSendMessage, useSendingTemplates } from "./workspaceQueries";
import { workspaceWords } from "./workspaceWords";
import styles from "./Composer.module.css";

const words = workspaceWords.composer;
const refusalWords = workspaceWords.refusals;
const maxBody: Record<Channel, number> = { Sms: 1600, Email: 100_000 };
const maxSubject = 200;
/** After a send, the history is read again this long after (no push says a message was sent or delivered). */
const deliveryRereadsMs = [10_000, 60_000] as const;
/**
 * After a send, the acting lead alone is read again sooner too (final review B-I1): the sending job stamps its first response within
 * seconds and no push says so, and a lead change made from the copy before the stamp is refused. Then again with the history.
 */
const stampRereadsMs = [2_000, 5_000] as const;

/** One of the customer's own numbers or addresses for a channel, with its consent as the page read it. */
interface Point {
  id: string;
  /** As the server lists it (sent back as it is). */
  value: string;
  shown: string;
  label: string;
  isPrimary: boolean;
  consent: "OptIn" | "OptOut" | "None";
  consentAt: string | undefined;
  bouncedAt: string | undefined;
}

function pointsOf(customer: CustomerRecord, channel: Channel): Point[] {
  const list =
    channel === "Sms"
      ? customer.phones.map((p) => ({ id: p.id, value: p.number, shown: formatPhone(p.number), label: p.label, isPrimary: p.isPrimary, consents: p.consents, bouncedAt: undefined }))
      : customer.emails.map((e) => ({ id: e.id, value: e.address, shown: e.address, label: e.label, isPrimary: e.isPrimary, consents: e.consents, bouncedAt: e.undeliverableAt ?? undefined }));
  return list
    .map(({ consents, ...point }) => {
      const latest = consents.find((c) => c.channel === channel);
      return { ...point, label: customerWords.labels[point.label], consent: latest?.status ?? ("None" as const), consentAt: latest?.capturedAt };
    })
    .sort((a, b) => Number(b.isPrimary) - Number(a.isPrimary));
}

function defaultChannel(customer: CustomerRecord): Channel {
  if (customer.preferredContactMethod === "Email" && customer.emails.length > 0) return "Email";
  if (customer.preferredContactMethod === "Sms" && customer.phones.length > 0) return "Sms";
  return customer.phones.length > 0 || customer.emails.length === 0 ? "Sms" : "Email";
}

/** Merge fields as words in a template's preview: "{{customer.firstName}}" reads "[first name]" (the words module's list). */
const fieldWords: Readonly<Record<string, string>> = workspaceWords.composer.mergeFields;
const inWords = (text: string) => text.replace(/\{\{\s*([^}]*?)\s*\}\}/g, (all, field: string) => fieldWords[field.toLowerCase()] ?? all);

/** A template's text as the preview shows it: an email's HTML read as text (never put into the page as HTML), merge fields in words. */
const previewOf = (t: SendingTemplate) => inWords(t.channel === "Email" ? emailBodyAsText(t.body) : t.body);

/**
 * Writing to the customer (design 5.3): text or email, to one of the customer's own numbers or addresses with its consent said before
 * sending, a message of one's own or a template of the acting store, sent from the acting store and linked to the acting lead. A point
 * the customer asked not to be messaged at, or an address that bounced, turns Send off with the reason; a refusal is said in plain
 * words with the next step; nothing here offers a way round a consent or opt-out rule. What is typed lives in the workspace (memory
 * only) and is kept after any refusal; the message is never logged, stored, put in an address or announced.
 */
export function Composer() {
  const ws = useWorkspace();
  const { customer, draft, setDraft, actingStoreId, actingStoreName, zone } = ws;
  const auth = useAuth();
  const toast = useToast();
  const queryClient = useQueryClient();
  const runOnce = useSingleFlight();
  const send = useSendMessage();
  const ids = useId();
  const messageRef = useRef<HTMLTextAreaElement>(null);
  const subjectRef = useRef<HTMLInputElement>(null);
  const [refused, setRefused] = useState<unknown>(undefined);
  const [fieldError, setFieldError] = useState<{ field: "body" | "subject"; message: string } | undefined>(undefined);
  const [consentOpen, setConsentOpen] = useState(false);
  // After a send the message field gets focus once it is on the page again (a template send brings it back in the next render).
  const focusMessage = useRef(false);
  useEffect(() => {
    if (!focusMessage.current || messageRef.current === null) return;
    focusMessage.current = false;
    messageRef.current.focus();
  });
  // A refusal belongs to the store that was asked: a change of store clears it (and any field error), and keeps the draft.
  const [refusedAt, setRefusedAt] = useState(actingStoreId);
  if (refusedAt !== actingStoreId) {
    setRefusedAt(actingStoreId);
    setRefused(undefined);
    setFieldError(undefined);
  }
  // The customer is read again after a refusal: until that read settles, no next step is offered (it may rest on stale consent).
  const customerFetching = useIsFetching({ queryKey: crmKeys.customer(customer.id) }) > 0;

  const channel = draft.channel ?? defaultChannel(customer);
  const points = pointsOf(customer, channel);
  const chosen = points.find((p) => p.id === draft.to[channel]) ?? points[0];
  const templates = useSendingTemplates(actingStoreId, channel, true);
  const template = draft.templateId === "" ? undefined : templates.data?.find((t) => t.id === draft.templateId);
  const day = (instant: string) => formatStoreDate(instant, zone);
  const sentLength = (text: string) => (channel === "Email" ? escapeEmailText(text).length : text.length);

  // The history is read again after a send, since no push tells of a message sent or delivered; the timers go with the composer.
  const rereads = useRef<number[]>([]);
  useEffect(
    () => () => {
      for (const timer of rereads.current) window.clearTimeout(timer);
    },
    [],
  );

  const change = (next: Partial<typeof draft>) => {
    setDraft((d) => ({ ...d, ...next }));
  };
  const clearRefusal = () => {
    setRefused(undefined);
    setFieldError(undefined);
  };

  const blocked =
    chosen === undefined
      ? undefined
      : chosen.consent === "OptOut"
        ? channel === "Sms"
          ? refusalWords.textsOptedOut
          : refusalWords.emailOptedOut
        : channel === "Email" && chosen.bouncedAt !== undefined
          ? { ...refusalWords.bounced, action: "details" as const }
          : undefined;
  const refusal =
    refused === undefined
      ? undefined
      : refusalFor(refused, {
          channel,
          storeName: actingStoreName,
          zone,
          pointConsent: chosen?.consent,
          canRecordConsent: ws.canLogForCustomer,
        });
  const notice: { title: string; next: string; action?: "recordConsent" | "details" | undefined } | undefined = refusal ?? blocked;
  const noticeId = `${ids}-notice`;
  const consentId = `${ids}-consent`;
  const otherOptedOut = points.filter((p) => p !== chosen && p.consent === "OptOut");
  const canRecordAgreement = ws.canLogForCustomer && channel === "Sms" && chosen?.consent === "None";

  const actionFor = (action: "recordConsent" | "details" | undefined) => {
    if (refused !== undefined && customerFetching) return undefined;
    if (action === "recordConsent" && canRecordAgreement) {
      return {
        label: words.recordAgreement,
        onClick: () => {
          setConsentOpen(true);
        },
      };
    }
    if (action === "details" && ws.showDetails !== undefined) return { label: words.openDetails, onClick: ws.showDetails };
    return undefined;
  };

  const submit = () =>
    runOnce(async () => {
      if (chosen === undefined || blocked !== undefined) return;
      clearRefusal();
      const body = draft.body.trim();
      const subject = draft.subject.trim();
      const tooLittle = template === undefined && body === "";
      // An email is measured as the server measures it: the escaped text that is sent.
      const tooMuch = template === undefined && sentLength(body) > maxBody[channel];
      if (tooLittle || tooMuch) {
        setFieldError({ field: "body", message: tooLittle ? words.typeMessage : words.tooLong(maxBody[channel]) });
        messageRef.current?.focus();
        return;
      }
      if (channel === "Email" && subject.length > maxSubject) {
        setFieldError({ field: "subject", message: words.subjectTooLong });
        subjectRef.current?.focus();
        return;
      }
      try {
        await send.mutateAsync({
          customerId: customer.id,
          channel,
          contactPoint: chosen.value,
          storeId: actingStoreId,
          leadId: ws.actingLeadId,
          templateId: template?.id,
          // An email's typed text is escaped for the customer's inbox (see escapeEmailText): the server sends it as HTML.
          body: template === undefined ? (channel === "Email" ? escapeEmailText(body) : body) : undefined,
          subject: channel === "Email" && subject !== "" ? subject : undefined,
        });
        send.reset();
        change({ body: "", subject: "", templateId: "" });
        toast.show(words.queued);
        // The sending job records the lead's first response when it runs, which changes the lead's version with no push: the acting
        // lead is read again with the history, so the lead page's next change carries the new version (Task 13).
        const leadId = ws.actingLeadId;
        if (leadId !== undefined) {
          for (const after of stampRereadsMs) {
            rereads.current.push(
              window.setTimeout(() => {
                void queryClient.invalidateQueries({ queryKey: crmKeys.lead(leadId) });
              }, after),
            );
          }
        }
        for (const after of deliveryRereadsMs) {
          rereads.current.push(
            window.setTimeout(() => {
              void queryClient.invalidateQueries({ queryKey: crmKeys.timeline(customer.id) });
              if (leadId !== undefined) void queryClient.invalidateQueries({ queryKey: crmKeys.lead(leadId) });
            }, after),
          );
        }
        focusMessage.current = true;
      } catch (error) {
        send.reset();
        if (isSessionEnded(error)) return;
        setRefused(error);
        // What the refusal may have changed on the page is read again: the customer's consent and bounces, the store's templates, the
        // history (an unclear failure may have queued it), and who the person is (a permission taken away).
        void queryClient.invalidateQueries({ queryKey: crmKeys.customer(customer.id) });
        void queryClient.invalidateQueries({ queryKey: crmKeys.templates(actingStoreId, channel) });
        void queryClient.invalidateQueries({ queryKey: crmKeys.timeline(customer.id) });
        if (mayBeAccessChange(error)) void auth.refresh();
      }
    });

  return (
    <section aria-labelledby={`${ids}-heading`} className={styles.composer}>
      <h2 id={`${ids}-heading`} className={styles.heading}>
        {words.heading}
      </h2>
      <p className={styles.from}>{words.from(actingStoreName)}</p>
      <fieldset className={styles.channels}>
        <legend className={styles.legend}>{words.channel}</legend>
        {(["Sms", "Email"] as const).map((c) => (
          <label key={c} className={styles.radio}>
            <input
              type="radio"
              name={`${ids}-channel`}
              value={c}
              checked={channel === c}
              onChange={() => {
                clearRefusal();
                change({ channel: c, templateId: "" });
              }}
            />
            {c === "Sms" ? words.text : words.email}
          </label>
        ))}
      </fieldset>

      {chosen === undefined ? (
        <p className={styles.line}>{channel === "Sms" ? words.noPhone : words.noEmail}</p>
      ) : (
        <form
          className={styles.form}
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
        >
          <Field label={words.to}>
            <Select
              value={chosen.id}
              aria-describedby={consentId}
              onChange={(event) => {
                clearRefusal();
                change({ to: { ...draft.to, [channel]: event.target.value } });
              }}
            >
              {points.map((p) => (
                <option key={p.id} value={p.id}>
                  {[
                    words.point(p.label, p.shown),
                    ...(p.consent === "OptOut" ? [words.pointOptedOut(channel)] : []),
                    ...(channel === "Email" && p.bouncedAt !== undefined && p.consent !== "OptOut" ? [words.pointBounced] : []),
                  ].join(", ")}
                </option>
              ))}
            </Select>
          </Field>
          <div id={consentId} className={styles.consent}>
            <p className={styles.line}>
              {chosen.consent === "None"
                ? customerWords.consent.none(channel)
                : chosen.consent === "OptIn"
                  ? customerWords.consent.agreed(channel, day(chosen.consentAt ?? ""))
                  : customerWords.consent.optedOut(channel, day(chosen.consentAt ?? ""))}
              {canRecordAgreement && (
                <>
                  {" "}
                  <Button
                    variant="link"
                    onClick={() => {
                      setConsentOpen(true);
                    }}
                  >
                    {words.recordAgreement}
                  </Button>
                </>
              )}
            </p>
            {chosen.bouncedAt !== undefined && <p className={styles.line}>{customerWords.consent.bounced(day(chosen.bouncedAt))}</p>}
            {otherOptedOut.map((p) => (
              <p key={p.id} className={styles.muted}>
                {words.otherOptedOut(channel, p.shown)}
              </p>
            ))}
          </div>

          <Field label={words.template} error={templates.isError ? words.templatesFailed : undefined}>
            <Select
              value={template?.id ?? ""}
              onChange={(event) => {
                clearRefusal();
                change({ templateId: event.target.value });
              }}
            >
              <option value="">{words.writeOwn}</option>
              {(templates.data ?? []).map((t) => (
                <option key={t.id} value={t.id}>
                  {t.name}
                </option>
              ))}
            </Select>
          </Field>

          {channel === "Email" && (
            <Field
              label={words.subject}
              help={template === undefined ? undefined : words.subjectHelp}
              error={fieldError?.field === "subject" ? fieldError.message : undefined}
            >
              <TextInput
                ref={subjectRef}
                value={draft.subject}
                autoComplete="off"
                onChange={(event) => {
                  change({ subject: event.target.value });
                }}
              />
            </Field>
          )}

          {template === undefined ? (
            <>
              <Field label={words.message} error={fieldError?.field === "body" ? fieldError.message : undefined}>
                <TextArea
                  ref={messageRef}
                  rows={5}
                  value={draft.body}
                  onChange={(event) => {
                    change({ body: event.target.value });
                  }}
                />
              </Field>
              <CharacterCount value={channel === "Email" ? escapeEmailText(draft.body.trim()) : draft.body} max={maxBody[channel]} always />
            </>
          ) : (
            <div className={styles.preview}>
              <p className={styles.previewLabel}>{words.templateText}</p>
              {channel === "Email" && template.subject !== null && <p className={styles.line}>{workspaceWords.history.subject(inWords(template.subject))}</p>}
              <p className={styles.previewText}>{previewOf(template)}</p>
              <p className={styles.muted}>{words.templateFilled}</p>
            </div>
          )}

          {notice !== undefined && (
            <div id={noticeId}>
              {refusal !== undefined ? (
                <Banner tone="bad" title={refusal.title} action={actionFor(refusal.action)}>
                  <p>{refusal.next}</p>
                </Banner>
              ) : (
                <div className={styles.blocked}>
                  <p className={styles.blockedTitle}>{notice.title}</p>
                  <p className={styles.line}>{notice.next}</p>
                  {(() => {
                    const action = actionFor(notice.action);
                    return action === undefined ? null : (
                      <Button variant="link" onClick={action.onClick}>
                        {action.label}
                      </Button>
                    );
                  })()}
                </div>
              )}
            </div>
          )}

          <div className={styles.actions}>
            <Button type="submit" variant="primary" busy={send.isPending} aria-disabled={blocked !== undefined ? true : undefined} aria-describedby={notice === undefined ? undefined : noticeId}>
              {words.send(channel)}
            </Button>
          </div>
        </form>
      )}

      {consentOpen && chosen !== undefined && (
        <ConsentDialog
          customerId={customer.id}
          channel="Sms"
          status="OptIn"
          contactPoint={chosen.value}
          shown={chosen.shown}
          onClose={() => {
            setConsentOpen(false);
            clearRefusal();
          }}
          returnFocusTo={() => messageRef.current}
        />
      )}
    </section>
  );
}
