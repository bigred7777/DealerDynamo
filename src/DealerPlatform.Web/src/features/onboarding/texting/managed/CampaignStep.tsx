import { zodResolver } from "@hookform/resolvers/zod";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useFieldArray, useForm } from "react-hook-form";
import { Link } from "react-router";
import { readApi } from "../../../../api/client";
import { ifMatchFromRowVersion } from "../../../../api/etag";
import { ApiError, toApiError } from "../../../../api/problem";
import { isSessionEnded } from "../../../../api/queryClient";
import { useAppMutation } from "../../../../api/useAppMutation";
import { paths } from "../../../../app/paths";
import { useSingleFlight } from "../../../../app/useSingleFlight";
import { Banner, Button, Field, Select, Spinner, TextArea, TextInput } from "../../../../ui";
import { ActionOutcome } from "../../ActionOutcome";
import { ConfirmActionDialog } from "../../ConfirmActionDialog";
import styles from "../../Onboarding.module.css";
import { describeStepError } from "../../onboardingReasons";
import { onboardingTabs } from "../../stepCatalog";
import { StepPanel } from "../../StepPanel";
import { useStepReadOnly } from "../../stepReadOnly";
import type { StepView } from "../../types";
import { onboardingKey } from "../../useOnboarding";
import {
  campaignSchema,
  defaultThroughput,
  maxSamples,
  maxThroughput,
  minSamples,
  minThroughput,
  throughputSchema,
  useCases,
  type CampaignValues,
  type ThroughputValues,
} from "../forms";
import { blockedWords, type TextingStepProps } from "../stepProps";
import { useStepRun } from "../useStepRun";

const perMinute = (value: number) => `${value.toLocaleString("en-US")} ${value === 1 ? "text" : "texts"} a minute`;

/**
 * The campaign's throughput (`setCampaignThroughput`, `PUT .../sms/campaign/throughput`, `{rooftopId, throughputPerMinute, reason?}`,
 * 1 to 6000, `If-Match` = the campaign step's row version, required): it paces the dealer's text campaigns. A value set here is never
 * replaced by the carrier's. The version is pinned when the form opens; 412 or 428 mean someone changed the step meanwhile.
 */
function ThroughputForm({ tenantId, rooftopId, campaign, onDone }: { tenantId: string; rooftopId: string | null; campaign: StepView; onDone: () => void }) {
  const queryClient = useQueryClient();
  const runOnce = useSingleFlight();
  const [pinned] = useState(campaign.rowVersion);
  const [problem, setProblem] = useState<string | undefined>(undefined);
  const bannerRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);
  const {
    register,
    handleSubmit,
    formState: { errors, isSubmitting },
  } = useForm<ThroughputValues>({
    resolver: zodResolver(throughputSchema),
    defaultValues: { perMinute: String(campaign.throughputPerMinute ?? defaultThroughput), reason: "" },
  });
  const save = useAppMutation({
    gcTime: 0,
    mutationFn: async (values: ThroughputValues, { api }) => {
      if (pinned === null) throw new ApiError(428, "This change needs the record's current version. Reload it and try again.");
      const reason = values.reason.trim();
      const { error, response } = await api.PUT("/ops/tenants/{tenantId}/onboarding/sms/campaign/throughput", {
        params: { path: { tenantId }, header: ifMatchFromRowVersion(pinned) },
        body: { rooftopId, throughputPerMinute: Number(values.perMinute), ...(reason === "" ? {} : { reason }) },
      });
      if (!response.ok) throw toApiError(response, error);
    },
  });
  return (
    <form
      noValidate
      className={styles.inputs}
      aria-label="Campaign throughput"
      onSubmit={(event) => {
        setProblem(undefined);
        void handleSubmit(async (values) => {
          await runOnce(async () => {
            try {
              await save.mutateAsync(values);
            } catch (error) {
              if (isSessionEnded(error)) return;
              void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
              if (error instanceof ApiError && (error.status === 412 || error.status === 428)) {
                setProblem("Someone changed the campaign after you opened this form, so nothing was saved. Close it and open it again to see the current value.");
              } else if (!(error instanceof ApiError) || error.status >= 500) {
                setProblem("We could not confirm whether the throughput was saved. Check the value shown before you try again.");
              } else {
                setProblem(error.reasonCode === undefined ? "The throughput was not saved." : describeStepError(error.reasonCode).title);
              }
              return;
            }
            void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
            onDone();
          });
        })(event);
      }}
    >
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner tone="bad" title={problem} />
        </div>
      )}
      <Field
        label="Texts a minute"
        required
        help={`From ${String(minThroughput)} to ${maxThroughput.toLocaleString("en-US")}. A value set here is kept even when the carrier reports another.`}
        error={errors.perMinute?.message}
      >
        <TextInput inputMode="numeric" {...register("perMinute")} />
      </Field>
      <Field label="Reason" help="Optional. Kept in the dealer's history with your name." error={errors.reason?.message}>
        <TextInput {...register("reason")} />
      </Field>
      <div className={styles.refresh}>
        <Button type="submit" variant="primary" busy={isSubmitting || save.isPending}>
          Save throughput
        </Button>
        <Button variant="secondary" disabled={isSubmitting || save.isPending} onClick={onDone}>
          Cancel
        </Button>
      </div>
    </form>
  );
}

/** The campaign's opt-in wording (`getCampaignText`), read-only. */
function CampaignWording({ tenantId, rooftopId, submitted }: { tenantId: string; rooftopId: string | null; submitted: boolean }) {
  const text = useQuery({
    queryKey: [...onboardingKey(tenantId), "campaignText", rooftopId ?? "group"],
    queryFn: async ({ signal }) => {
      const { data, error, response } = await readApi.GET("/ops/tenants/{tenantId}/onboarding/sms/campaign-text", {
        params: { path: { tenantId }, query: rooftopId === null ? {} : { rooftopId } },
        signal,
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data.optInDescription;
    },
    staleTime: 30_000,
  });
  return (
    <section aria-label="Opt-in wording" className={styles.inputs}>
      <h4 className={styles.subheading}>
        {submitted ? "Today's wording (what was registered may differ if lead sources changed since)" : "The wording that will be registered"}
      </h4>
      {text.isPending ? (
        <Spinner label="Loading the wording" />
      ) : text.data === undefined ? (
        <p className={styles.line}>The wording could not be loaded. It is still registered as the server builds it.</p>
      ) : (
        <blockquote className={styles.quote}>{text.data}</blockquote>
      )}
      <p className={styles.muted}>
        It names lead providers only while third-party consent is allowed. <Link to={paths.dealerSettings(tenantId)}>See the approved lead sources in Settings</Link>
      </p>
    </section>
  );
}

/**
 * "Campaign" (`provisionSmsCampaign`, `{rooftopId, useCase, sampleMessages}`): what the dealer will text about, with 2 to 5 sample
 * messages that each contain the business name as registered. The opt-in wording is the server's (`getCampaignText`), shown
 * read-only and not sent (the server registers the same). Once the campaign step exists, its throughput can be set.
 */
export function CampaignStep({ tenantId, step, ready, onRefresh, readOnly, unitName, blockedBy }: TextingStepProps) {
  const rooftopId = step.rooftopId;
  const showValues = useStepReadOnly() || readOnly;
  const {
    register,
    handleSubmit,
    control,
    formState: { errors },
  } = useForm<CampaignValues>({ resolver: zodResolver(campaignSchema), defaultValues: { useCase: "", samples: [{ text: "" }, { text: "" }] } });
  const samples = useFieldArray({ control, name: "samples" });
  const run = useStepRun({
    tenantId,
    step,
    send: (api, values: CampaignValues) =>
      api.POST("/ops/tenants/{tenantId}/onboarding/sms/campaign", {
        params: { path: { tenantId } },
        body: { rooftopId, useCase: values.useCase, sampleMessages: values.samples.map((s) => s.text.trim()) },
      }),
  });
  const [changingRate, setChangingRate] = useState(false);
  const state = step.status.state;
  const canRun = state !== "done" && state !== "waiting";
  const submitted = state === "done" || state === "waiting";
  const refusal = run.action.outcome?.outcome.kind === "refused" ? run.action.outcome.outcome : undefined;
  const sampleRefusal = refusal?.fieldErrors?.["sampleMessages"]?.[0];
  const sampleError = sampleRefusal === undefined ? undefined : sampleRefusal === "sample-must-name-brand" ? describeStepError(sampleRefusal).title : "Check the sample messages.";
  const campaign = step.view;
  const rate = campaign?.throughputPerMinute ?? null;

  return (
    <StepPanel
      step={step}
      lastRefreshed={ready.readAt}
      onRefresh={onRefresh}
      readOnly={readOnly}
      onRun={
        canRun
          ? () => {
              void handleSubmit((values) => {
                run.ask(values);
              })();
            }
          : undefined
      }
      runLabel="Submit the campaign"
      runBusy={run.action.busy}
      runUnavailable={canRun ? blockedWords(blockedBy) : undefined}
      outcome={
        <ActionOutcome
          outcome={run.action.outcome}
          owner={{ track: step.definition.track, rooftopId: step.rooftopId, view: step.view }}
          onShown={run.action.shown}
          tracks={onboardingTabs.texting}
          hasFieldErrors={refusal?.fieldErrors !== undefined}
          doneText="The campaign was sent to the carriers for review."
        />
      }
    >
      <CampaignWording tenantId={tenantId} rooftopId={rooftopId} submitted={submitted} />
      {canRun && !showValues && (
        <form
          noValidate
          className={styles.inputs}
          aria-label="Campaign details"
          onSubmit={(event) => {
            event.preventDefault();
          }}
        >
          <Field label="What the dealer will text about" required error={errors.useCase?.message ?? (refusal?.fieldErrors?.["useCase"] === undefined ? undefined : "Choose again.")}>
            <Select {...register("useCase")}>
              <option value="">Choose the use case</option>
              {useCases.map((u) => (
                <option key={u.value} value={u.value}>
                  {u.label}
                </option>
              ))}
            </Select>
          </Field>
          <p className={styles.line}>
            Sample messages: {minSamples} to {maxSamples}, each at least 20 characters. Each sample must contain the business name exactly as registered
            (the legal name in Business details).
          </p>
          {sampleError !== undefined && <p className={styles.line}>{sampleError}</p>}
          {samples.fields.map((field, index) => (
            <div key={field.id} className={styles.refresh}>
              <Field label={`Sample message ${String(index + 1)}`} required error={errors.samples?.[index]?.text?.message}>
                {/* eslint-disable-next-line @typescript-eslint/restrict-template-expressions -- the field array's own path type */}
                <TextArea {...register(`samples.${index}.text` as const)} />
              </Field>
              {samples.fields.length > minSamples && (
                <Button
                  variant="secondary"
                  onClick={() => {
                    samples.remove(index);
                  }}
                >
                  Remove sample {index + 1}
                </Button>
              )}
            </div>
          ))}
          {errors.samples?.message !== undefined && <p className={styles.line}>{errors.samples.message}</p>}
          {samples.fields.length < maxSamples && (
            <Button
              variant="secondary"
              onClick={() => {
                samples.append({ text: "" });
              }}
            >
              Add a sample message
            </Button>
          )}
        </form>
      )}
      {campaign?.id != null && (
        <section aria-label="Campaign throughput" className={styles.inputs}>
          <h4 className={styles.subheading}>Throughput</h4>
          <p className={styles.line}>
            {rate === null
              ? `${perMinute(defaultThroughput)} (the default, until the carrier reports a rate).`
              : `${perMinute(rate)}. The dealer's text campaigns are sent at this pace.`}
          </p>
          {!readOnly &&
            (changingRate ? (
              <ThroughputForm
                tenantId={tenantId}
                rooftopId={rooftopId}
                campaign={campaign}
                onDone={() => {
                  setChangingRate(false);
                }}
              />
            ) : (
              <Button
                variant="secondary"
                onClick={() => {
                  setChangingRate(true);
                }}
              >
                Change throughput
              </Button>
            ))}
        </section>
      )}
      {run.pending !== undefined && (
        <ConfirmActionDialog
          title={`Submit the campaign of ${unitName} to the carriers?`}
          confirmLabel="Submit the campaign"
          tone="danger"
          busy={run.action.busy}
          onClose={run.cancel}
          onConfirm={() => void run.confirm()}
        >
          <p className={styles.line}>The use case, the sample messages and the opt-in wording go to the carriers for review, which can take several days.</p>
          <p className={styles.line}>Twilio charges for this. It cannot be changed while the carriers review it.</p>
        </ConfirmActionDialog>
      )}
    </StepPanel>
  );
}
