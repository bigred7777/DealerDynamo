import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { z } from "zod";
import { ifMatchFromRowVersion } from "../../../api/etag";
import { ApiError, reasonCodeOf, toApiError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAppMutation } from "../../../api/useAppMutation";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog, Field, Select, TextArea, useToast } from "../../../ui";
import { CharacterCount } from "../../settings/CharacterCount";
import styles from "../Onboarding.module.css";
import { brandUnitOf, unitOf } from "../onboardingModel";
import { describeStepError } from "../onboardingReasons";
import { ReasonLines } from "../ReasonLines";
import type { Connection, TrackView, UnitView } from "../types";
import { canRevert, revertVersion } from "./brandUnits";
import { onboardingKey } from "../useOnboarding";

export interface Store {
  id: string;
  name: string;
}

const reasonSchema = z.object({
  reason: z.string().trim().min(1, { error: "Enter a reason." }).max(500, { error: "Enter a reason of at most 500 characters." }),
});
type ReasonValues = z.input<typeof reasonSchema>;

/**
 * "Stop registering {store} separately" (`revertBrandUnit`, `POST .../sms-brand/{rooftopId}/revert`, `{reason}`): deletes the store's
 * own registration (its steps and saved business details), so it is back on the group's. `If-Match` is the version from when the
 * dialog opened. 412 or 428: changed meanwhile, the reason stays (close and open again to see it). The server's refusals (the brand
 * registered or under way, something created at Twilio) are said in plain words.
 */
function RevertDialog({ tenantId, store, unit, onClose, onDone }: { tenantId: string; store: Store; unit: UnitView | undefined; onClose: () => void; onDone: () => void }) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const runOnce = useSingleFlight();
  const formId = useId();
  const [pinned] = useState(revertVersion(unit));
  const [problem, setProblem] = useState<{ id: number; title: string; code?: string | undefined } | undefined>(undefined);
  const bannerRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);
  const {
    register,
    handleSubmit,
    control,
    formState: { errors, isSubmitting },
  } = useForm<ReasonValues>({ resolver: zodResolver(reasonSchema), defaultValues: { reason: "" } });
  const reason = useWatch({ control, name: "reason" });
  const revert = useAppMutation({
    gcTime: 0,
    mutationFn: async (values: ReasonValues, { api }) => {
      const { error, response } = await api.POST("/ops/tenants/{tenantId}/onboarding/sms-brand/{rooftopId}/revert", {
        params: { path: { tenantId, rooftopId: store.id }, ...(pinned === null ? {} : { header: ifMatchFromRowVersion(pinned) }) },
        body: { reason: values.reason.trim() },
      });
      if (!response.ok) throw toApiError(response, error);
    },
  });
  const show = (title: string, code?: string) => {
    setProblem((previous) => ({ id: (previous?.id ?? 0) + 1, title, code }));
  };
  const busy = isSubmitting || revert.isPending;
  return (
    <Dialog
      title={`Stop registering ${store.name} separately?`}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button type="submit" form={formId} variant="danger" busy={busy}>
            Stop registering separately
          </Button>
        </>
      }
    >
      <div className={styles.dialogText}>
        {problem !== undefined && (
          <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
            <Banner key={problem.id} tone="bad" title={problem.title}>
              {problem.code !== undefined && <ReasonLines code={problem.code} />}
            </Banner>
          </div>
        )}
        <p className={styles.line}>The store's saved business details and its own setup steps are deleted. It goes back to the group's registration.</p>
        <form
          id={formId}
          noValidate
          onSubmit={(event) => {
            setProblem(undefined);
            void handleSubmit(async (values) => {
              await runOnce(async () => {
                try {
                  await revert.mutateAsync(values);
                } catch (error) {
                  if (isSessionEnded(error)) return;
                  void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
                  if (!(error instanceof ApiError) || error.status >= 500) show("We could not confirm whether the store's registration was undone. Close this window and check.");
                  else if (error.status === 412 || error.status === 428) show("Someone changed the store's registration after you opened this window, so nothing was changed. Close it and check.");
                  else {
                    const code = reasonCodeOf(error);
                    show(code === undefined ? "The store's registration was not undone." : describeStepError(code).title, code);
                  }
                  return;
                }
                void queryClient.invalidateQueries({ queryKey: onboardingKey(tenantId) });
                onDone();
                toast.show(`${store.name} is back on the group's registration.`);
              });
            })(event);
          }}
        >
          <Field label="Reason" required help="Why the store is not registered separately. It is kept in the dealer's history with your name." error={errors.reason?.message}>
            <TextArea {...register("reason")} />
          </Field>
          <CharacterCount value={reason} max={500} />
        </form>
      </div>
    </Dialog>
  );
}

export interface BrandControlsProps {
  tenantId: string;
  dealerName: string;
  stores: readonly Store[];
  tracks: readonly TrackView[];
  connections: readonly Connection[];
  /** The brand unit shown: null for the group, else a store's id. */
  brand: string | null;
  /** The stores with a brand unit of their own in the server's list, or being registered here. */
  storeUnits: readonly string[];
  store: string | undefined;
  readOnly: boolean;
  /** Show another brand unit (null: the group); `register` when starting a store's own registration (opens its business details). */
  onBrand: (brand: string | null, register?: boolean) => void;
  onStore: (store: string) => void;
}

/**
 * Which brand registration and which store the wizard shows. "Register a store under its own tax ID" (after a confirmation) shows that
 * store's own brand steps from Business details; saving those details creates its registration. "Stop registering {store}
 * separately" is offered only while the server would allow it.
 */
export function BrandControls({ tenantId, dealerName, stores, tracks, connections, brand, storeUnits, store, readOnly, onBrand, onStore }: BrandControlsProps) {
  const [registering, setRegistering] = useState(false);
  const [candidate, setCandidate] = useState("");
  const [reverting, setReverting] = useState(false);
  // After "Register separately" or a revert, focus goes to the Brand registration selector (the button that opened the dialog may be gone,
  // and the selector shows what changed). The dialog returns focus to its opener in a task queued as it closes, so this is queued after.
  const brandSelectRef = useRef<HTMLSelectElement>(null);
  const [focusBrand, setFocusBrand] = useState(0);
  useEffect(() => {
    if (focusBrand === 0) return;
    const timer = setTimeout(() => {
      brandSelectRef.current?.focus();
    }, 0);
    return () => {
      clearTimeout(timer);
    };
  }, [focusBrand]);
  const others = stores.filter((s) => !storeUnits.includes(s.id));
  const brandStore = brand === null ? undefined : stores.find((s) => s.id === brand);
  const unit = brand === null ? undefined : unitOf(tracks, "SmsBrand", brand);
  const name = (id: string) => stores.find((s) => s.id === id)?.name ?? "A store";
  const chosen = stores.find((s) => s.id === candidate);
  return (
    <div className={styles.selectors}>
      <Field label="Brand registration" help="A store with its own tax ID is registered separately from the group.">
        <Select
          ref={brandSelectRef}
          value={brand ?? ""}
          className={styles.selector}
          onChange={(event) => {
            onBrand(event.target.value === "" ? null : event.target.value);
          }}
        >
          <option value="">{dealerName} (whole group)</option>
          {storeUnits.map((id) => (
            <option key={id} value={id}>
              {name(id)} (registered separately)
            </option>
          ))}
        </Select>
      </Field>
      <Field label="Store" help="The store whose phone number, test text and sign-off are shown.">
        <Select
          value={store ?? ""}
          className={styles.selector}
          onChange={(event) => {
            onStore(event.target.value);
          }}
        >
          {stores.map((s) => (
            <option key={s.id} value={s.id}>
              {s.name} ({brandUnitOf(tracks, s.id) === s.id ? "texts under its own registration" : "texts under the group's registration"})
            </option>
          ))}
        </Select>
      </Field>
      {!readOnly && others.length > 0 && (
        <Button
          variant="secondary"
          onClick={() => {
            setCandidate(others[0]?.id ?? "");
            setRegistering(true);
          }}
        >
          Register a store under its own tax ID
        </Button>
      )}
      {!readOnly && brandStore !== undefined && canRevert(unit, connections, brandStore.id) && unit !== undefined && (
        <Button
          variant="secondary"
          onClick={() => {
            setReverting(true);
          }}
        >
          Stop registering {brandStore.name} separately
        </Button>
      )}
      {registering && (
        <Dialog
          title="Register a store under its own tax ID?"
          onClose={() => {
            setRegistering(false);
          }}
          footer={
            <>
              <Button
                variant="secondary"
                onClick={() => {
                  setRegistering(false);
                }}
              >
                Cancel
              </Button>
              <Button
                variant="primary"
                onClick={() => {
                  setRegistering(false);
                  if (chosen !== undefined) onBrand(chosen.id, true);
                  setFocusBrand((n) => n + 1);
                }}
              >
                Register separately
              </Button>
            </>
          }
        >
          <div className={styles.dialogText}>
            <Field label="Store">
              <Select
                value={candidate}
                onChange={(event) => {
                  setCandidate(event.target.value);
                }}
              >
                {others.map((s) => (
                  <option key={s.id} value={s.id}>
                    {s.name}
                  </option>
                ))}
              </Select>
            </Field>
            <p className={styles.line}>
              {chosen?.name ?? "The store"} gets its own business details, brand and campaign, and later a phone number of its own (raise its number limit
              in Contract limits first if it already has one).
            </p>
            <p className={styles.line}>
              It keeps texting through the group until it has its own Twilio account. Saving its business details starts the registration; it can be
              undone here until something is created at Twilio for it.
            </p>
          </div>
        </Dialog>
      )}
      {reverting && brandStore !== undefined && (
        <RevertDialog
          tenantId={tenantId}
          store={brandStore}
          unit={unit}
          onClose={() => {
            setReverting(false);
          }}
          onDone={() => {
            setReverting(false);
            onBrand(null);
            setFocusBrand((n) => n + 1);
          }}
        />
      )}
    </div>
  );
}
