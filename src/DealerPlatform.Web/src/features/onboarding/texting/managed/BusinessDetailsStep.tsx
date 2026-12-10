import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { ifMatchFromRowVersion } from "../../../../api/etag";
import { ApiError, reasonCodeOf, toApiError } from "../../../../api/problem";
import { isSessionEnded } from "../../../../api/queryClient";
import type { components } from "../../../../api/schema";
import { useAppMutation } from "../../../../api/useAppMutation";
import { useSingleFlight } from "../../../../app/useSingleFlight";
import { Banner, Button, Field, Select, TextInput } from "../../../../ui";
import { useOptionalActionStore } from "../../actionStore";
import styles from "../../Onboarding.module.css";
import { serverStep, stepKey, unitOf } from "../../onboardingModel";
import { describeStepError } from "../../onboardingReasons";
import { formatInstant, stateWords } from "../../onboardingStatus";
import { ReasonLines } from "../../ReasonLines";
import { StepPanel } from "../../StepPanel";
import { onboardingKey, type OnboardingData } from "../../useOnboarding";
import {
  businessProfileFields,
  businessProfileSchema,
  emptyBusinessProfile,
  mapProfileErrors,
  profileBody,
  usStateCodes,
  type BusinessProfileValues,
} from "../forms";
import type { TextingStepProps } from "../stepProps";

type ProfileRequest = components["schemas"]["OpsPutBusinessProfileRequest"];

interface Problem {
  id: number;
  title: string;
  lines: string[];
  code?: string | undefined;
  reload: boolean;
}

interface FormProps {
  tenantId: string;
  rooftopId: string | null;
  unitName: string;
  /** The profile's version when the form opened (null: none saved then): sent as `If-Match` until Reload pins a newer one. */
  openedWith: string | null;
  onCancel: (() => void) | undefined;
  onSaved: () => void;
}

/**
 * The business details form (`putBusinessProfile`). Write-only: the server never returns saved details, so it always starts empty
 * and says so. `If-Match` carries the profile version from when it opened (none when nothing was saved then). 412 or 428: someone
 * saved details meanwhile; everything typed stays and Reload pins the newer version. Field refusals land on their fields, in this
 * form's words. Nothing typed is kept anywhere after saving: the mutation keeps no variables (`gcTime: 0`), the form is emptied, and
 * no value is put in the address, the query cache, a message or a log. The tax ID field turns autocomplete off and is never shown back.
 */
function BusinessDetailsForm({ tenantId, rooftopId, unitName, openedWith, onCancel, onSaved }: FormProps) {
  const queryClient = useQueryClient();
  const store = useOptionalActionStore();
  const runOnce = useSingleFlight();
  const formId = useId();
  const bannerRef = useRef<HTMLDivElement>(null);
  const [pinned, setPinned] = useState(openedWith);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const [notice, setNotice] = useState("");
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    reset,
    formState: { errors, isSubmitting },
  } = useForm<BusinessProfileValues>({ resolver: zodResolver(businessProfileSchema), defaultValues: emptyBusinessProfile });
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);

  const save = useAppMutation({
    // The tax ID, address and contact are sensitive: the mutation keeps nothing once the run is over.
    gcTime: 0,
    mutationFn: async ({ body, version }: { body: ProfileRequest; version: string | null }, { api }) => {
      const { error, response } = await api.PUT("/ops/tenants/{tenantId}/onboarding/business-profile", {
        params: { path: { tenantId }, ...(version === null ? {} : { header: ifMatchFromRowVersion(version) }) },
        body,
      });
      if (!response.ok) throw toApiError(response, error);
    },
  });

  const show = (next: Omit<Problem, "id">) => {
    setProblem((previous) => ({ ...next, id: (previous?.id ?? 0) + 1 }));
  };

  const reload = async () => {
    try {
      await queryClient.refetchQueries({ queryKey: onboardingKey(tenantId) }, { throwOnError: true });
      const data = queryClient.getQueryData<OnboardingData>(onboardingKey(tenantId));
      const latest = serverStep(unitOf(data?.tracks ?? [], "SmsBrand", rooftopId), "business-profile");
      setPinned(latest?.profileRowVersion ?? null);
      setProblem(undefined);
      setNotice(
        latest?.hasProfile === true
          ? "Business details were saved by someone else. Saving now replaces them with what you typed."
          : "No business details are saved now. Saving stores what you typed.",
      );
    } catch {
      show({ title: "The business details could not be checked again.", lines: ["Try again in a moment. What you typed is still here."], reload: true });
    }
  };

  const failed = (error: unknown) => {
    if (!(error instanceof ApiError) || error.status >= 500) {
      void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
      show({
        title: "We could not confirm whether the business details were saved.",
        lines: ["What you typed is still here. Check the step's status before you save again."],
        reload: false,
      });
      return;
    }
    if (error.status === 401) return;
    if (error.status === 412 || error.status === 428) {
      show({
        title: `Someone saved business details for ${unitName} after you opened this form, so nothing was saved.`,
        lines: ["What you typed is still here. Reload to check, then save again."],
        reload: true,
      });
      return;
    }
    if (error.status === 400 && error.fieldErrors !== undefined) {
      const { fields, other } = mapProfileErrors(error.fieldErrors);
      const first = businessProfileFields.find((f) => fields[f] !== undefined);
      for (const field of businessProfileFields) {
        const message = fields[field];
        if (message !== undefined) setError(field, { type: "server", message });
      }
      if (first !== undefined) setFocus(first);
      if (first === undefined || other > 0) show({ title: "The business details were not saved.", lines: ["Check every field, then save again."], reload: false });
      return;
    }
    if (error.status === 403) {
      show({ title: "You do not have access to change this dealer's setup.", lines: ["If you think you should, ask whoever manages staff accounts."], reload: false });
      return;
    }
    const code = reasonCodeOf(error);
    show(
      code === undefined
        ? { title: "The business details were not saved.", lines: [error.message], reload: false }
        : { title: describeStepError(code).title, lines: [], code, reload: false },
    );
  };

  const onSubmit = async (values: BusinessProfileValues) => {
    await runOnce(async () => {
      try {
        await save.mutateAsync({ body: profileBody(values, rooftopId), version: pinned });
      } catch (error) {
        if (isSessionEnded(error)) return;
        failed(error);
        return;
      }
      store?.expectChange(stepKey("SmsBrand", rooftopId, "business-details"), stateWords.done);
      reset(emptyBusinessProfile);
      void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
      onSaved();
    });
  };

  const busy = isSubmitting || save.isPending;
  const off = { autoComplete: "off" } as const;
  return (
    <form
      id={formId}
      noValidate
      className={styles.inputs}
      aria-label={`Business details of ${unitName}`}
      onSubmit={(event) => {
        setProblem(undefined);
        void handleSubmit(onSubmit)(event);
      }}
    >
      <p className={styles.line}>Saved details are never shown again, so type every field, exactly as registered with the tax authorities.</p>
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner
            key={problem.id}
            tone="bad"
            title={problem.title}
            action={
              problem.reload
                ? {
                    label: "Reload",
                    onClick: () => {
                      void reload();
                    },
                  }
                : undefined
            }
          >
            {problem.lines.map((line) => (
              <p key={line} className={styles.line}>
                {line}
              </p>
            ))}
            {problem.code !== undefined && <ReasonLines code={problem.code} />}
          </Banner>
        </div>
      )}
      <span aria-live="polite" className={styles.muted}>
        {notice}
      </span>
      <Field label="Legal name" required help="The business's name exactly as on its tax registration." error={errors.legalName?.message}>
        <TextInput {...off} {...register("legalName")} />
      </Field>
      <Field label="Tax ID (EIN)" required help="12-3456789 or 9 digits. It is never shown again." error={errors.ein?.message}>
        <TextInput {...off} inputMode="numeric" {...register("ein")} />
      </Field>
      <Field label="Street address" required error={errors.street?.message}>
        <TextInput {...off} {...register("street")} />
      </Field>
      <Field label="City" required error={errors.city?.message}>
        <TextInput {...off} {...register("city")} />
      </Field>
      <Field label="State" required error={errors.state?.message}>
        <Select {...register("state")}>
          <option value="">Choose a state</option>
          {usStateCodes.map((code) => (
            <option key={code} value={code}>
              {code}
            </option>
          ))}
        </Select>
      </Field>
      <Field label="ZIP code" required error={errors.postalCode?.message}>
        <TextInput {...off} inputMode="numeric" {...register("postalCode")} />
      </Field>
      <Field label="Contact's first name" required help="The person authorised to register the business." error={errors.firstName?.message}>
        <TextInput {...off} {...register("firstName")} />
      </Field>
      <Field label="Contact's last name" required error={errors.lastName?.message}>
        <TextInput {...off} {...register("lastName")} />
      </Field>
      <Field label="Contact's email" required error={errors.email?.message}>
        <TextInput {...off} type="email" {...register("email")} />
      </Field>
      <Field label="Contact's phone" required help="With its area code." error={errors.phone?.message}>
        <TextInput {...off} type="tel" {...register("phone")} />
      </Field>
      <Field label="Website" help="Optional, for example https://example.com." error={errors.website?.message}>
        <TextInput {...off} type="url" {...register("website")} />
      </Field>
      <div className={styles.refresh}>
        <Button type="submit" variant="primary" busy={busy}>
          Save business details
        </Button>
        {onCancel !== undefined && (
          <Button variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
        )}
      </div>
    </form>
  );
}

/**
 * "Business details": whether the brand unit's details are saved (`hasProfile`), and the write-only form. Locked while Twilio reviews
 * the details or once it approved them (a change would not reach Twilio and would change the business name the campaign is checked
 * against). After a save, a summary says what was entered, never the values ("Tax ID: entered").
 */
export function BusinessDetailsStep({ tenantId, step, ready, onRefresh, readOnly, unitName }: TextingStepProps) {
  const view = step.view;
  const saved = view?.hasProfile === true;
  const registration = view?.status;
  const locked = registration === "WaitingOnProvider" || registration === "Done";
  // Open from the start when nothing is saved, and from "Replace"; it stays open until saved or cancelled, whatever a re-read shows
  // meanwhile (someone else saving details must never take away what this person typed).
  const [editing, setEditing] = useState(!saved);
  const [justSaved, setJustSaved] = useState(false);
  const summaryRef = useRef<HTMLDivElement>(null);
  const replaceRef = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (justSaved) summaryRef.current?.focus();
  }, [justSaved]);

  const formOpen = !readOnly && !locked && editing;
  return (
    <StepPanel step={step} lastRefreshed={ready.readAt} onRefresh={onRefresh} readOnly={readOnly}>
      {saved && (
        <p className={styles.line}>
          Business details are saved{view.updatedAt === null ? "" : ` (last changed ${formatInstant(view.updatedAt)})`}.
        </p>
      )}
      {justSaved && (
        <div ref={summaryRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner tone="good" title="Business details saved.">
            <ul className={styles.facts}>
              <li>Legal name: entered</li>
              <li>Tax ID: entered</li>
              <li>Address: entered</li>
              <li>Contact: entered</li>
            </ul>
          </Banner>
        </div>
      )}
      {locked && (
        <p className={styles.line}>
          {registration === "Done"
            ? "Twilio has approved these business details, so they cannot be replaced here. Replacing approved details needs engineering."
            : "Twilio is reviewing these business details, so they cannot be replaced until it answers."}
        </p>
      )}
      {formOpen ? (
        <BusinessDetailsForm
          tenantId={tenantId}
          rooftopId={step.rooftopId}
          unitName={unitName}
          openedWith={view?.profileRowVersion ?? null}
          onCancel={
            saved
              ? () => {
                  setEditing(false);
                  queueMicrotask(() => replaceRef.current?.focus());
                }
              : undefined
          }
          onSaved={() => {
            setEditing(false);
            setJustSaved(true);
          }}
        />
      ) : (
        saved &&
        !locked &&
        !readOnly && (
          <Button
            ref={replaceRef}
            variant="secondary"
            onClick={() => {
              setJustSaved(false);
              setEditing(true);
            }}
          >
            Replace business details
          </Button>
        )
      )}
    </StepPanel>
  );
}
