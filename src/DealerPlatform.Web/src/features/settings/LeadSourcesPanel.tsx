import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useForm, useWatch } from "react-hook-form";
import { Link } from "react-router";
import { ifMatchFromRowVersion } from "../../api/etag";
import { ApiError, NetworkError, reasonCodeOf, toApiError } from "../../api/problem";
import { isSessionEnded } from "../../api/queryClient";
import { describeReason } from "../../api/reasonCodes";
import type { components } from "../../api/schema";
import { useAppMutation } from "../../api/useAppMutation";
import { formatDate } from "../../app/dates";
import { paths } from "../../app/paths";
import { useAuth } from "../../app/useAuth";
import { useSingleFlight } from "../../app/useSingleFlight";
import { Banner, Button, CharacterCount, Dialog, ErrorState, Field, maxReasonLength, Select, Spinner, Table, TextArea, useToast, type Column } from "../../ui";
import shared from "../../ui/shared.module.css";
import { z } from "zod";
import { reasonSchema } from "./settingForm";
import { consentLimitState } from "./settingRows";
import styles from "./SettingsPage.module.css";
import { consentCountKey, consentSourcesKey, leadSourcesKey, useLeadSources } from "./useSettings";

type ApprovedSource = components["schemas"]["OpsThirdPartyConsentSourceView"];
const twilioNote =
  "The approved names are part of the texting campaign's registered opt-in wording, so after you add or remove a source, update the campaign text at Twilio to match.";

const removeEffect = "Texts that rely on consent from this source's leads will be refused from now on. Consent already recorded is kept.";

const addSchema = z.object({
  leadSourceId: z.string().min(1, { error: "Choose a lead source." }),
  reason: reasonSchema,
});
type AddValues = z.input<typeof addSchema>;
const removeSchema = z.object({ reason: reasonSchema });
type RemoveValues = z.input<typeof removeSchema>;

interface Problem {
  lines: string[];
  id: number;
}

/** Plain words for a refused add or remove; `refresh` when the lists should be read again (the refusal says they are out of date). */
function describeFailure(error: unknown, operation: "add" | "remove"): { lines: string[]; refresh: boolean; gone: boolean; reasonField?: string } | undefined {
  if (error instanceof NetworkError || (error instanceof ApiError && error.status >= 500)) {
    return { lines: ["We could not confirm whether the change was saved.", "Check the approved lead sources before you try again."], refresh: true, gone: false };
  }
  if (!(error instanceof ApiError)) return { lines: ["Something went wrong. Nothing was sent.", "Reload the page and try again."], refresh: false, gone: false };
  if (error.status === 401) return undefined;
  if (error.status === 403) return { lines: ["Nothing was saved.", "You do not have access to change this dealer's approved lead sources."], refresh: false, gone: false };
  if (operation === "remove" && error.status === 404) return { lines: ["That lead source was already removed from the approved list."], refresh: true, gone: true };
  if (operation === "add" && error.status === 409) return { lines: ["That lead source is already approved."], refresh: true, gone: true };
  if (error.status === 412 || error.status === 428) {
    // The version pinned when Remove was pressed is no longer the server's: the dialog closes and the list is read again.
    return { lines: ["Someone else changed this approved lead source. Check the list, then remove it again if that is still right."], refresh: true, gone: true };
  }
  if (error.status === 404) return { lines: ["Nothing was saved.", "This dealer no longer exists."], refresh: true, gone: false };
  if (error.status === 400 && error.fieldErrors !== undefined) {
    if (error.fieldErrors["reason"] !== undefined) return { lines: ["Nothing was saved."], refresh: false, gone: false, reasonField: `Enter a reason, up to ${String(maxReasonLength)} characters.` };
    if (error.fieldErrors["leadSourceId"] !== undefined) {
      return { lines: ["Nothing was saved.", "That lead source no longer exists. The list has been read again: choose another."], refresh: true, gone: false };
    }
  }
  const code = reasonCodeOf(error);
  if (code !== undefined) {
    const reason = describeReason(code);
    return { lines: ["Nothing was saved.", reason.title, reason.remedy, `Code for support: ${code}`], refresh: false, gone: false };
  }
  return { lines: ["Nothing was saved.", error.message], refresh: false, gone: false };
}

export interface LeadSourcesPanelProps {
  tenantId: string;
  /** A Closed dealer: the list is shown, nothing can be added or removed. */
  readOnly: boolean;
}

/**
 * The approved third-party lead sources (the allowlist the third-party consent override accepts). The list shows each source's name,
 * when it was added and by whom ("you" when it was the signed-in staff member, otherwise "staff"), and why. Add picks one of the
 * dealer's own lead sources not yet approved (`opsListLeadSources`) with a required reason; Remove asks for a reason in a dialog
 * that says what removing does. Whether the contract allows the override decides the note above the list. After a change, the
 * approved list and the contract limits tab's count are read again.
 */
export function LeadSourcesPanel({ tenantId, readOnly }: LeadSourcesPanelProps) {
  const queryClient = useQueryClient();
  const toast = useToast();
  const { operator } = useAuth();
  const { approved, available, entitlements } = useLeadSources(tenantId);
  const headingId = useId();
  const addButtonId = useId();
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<ApprovedSource | undefined>(undefined);
  const [notice, setNotice] = useState<{ id: number; text: string } | undefined>(undefined);
  const [focusTarget, setFocusTarget] = useState<{ id: string; serial: number } | undefined>(undefined);

  useEffect(() => {
    if (focusTarget !== undefined) document.getElementById(focusTarget.id)?.focus();
  }, [focusTarget]);
  const focusLater = (id: string) => {
    setFocusTarget((previous) => ({ id, serial: (previous?.serial ?? 0) + 1 }));
  };
  const say = (text: string) => {
    setNotice((previous) => ({ id: (previous?.id ?? 0) + 1, text }));
  };
  const refresh = async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: consentSourcesKey(tenantId) }),
      queryClient.invalidateQueries({ queryKey: leadSourcesKey(tenantId) }),
      queryClient.invalidateQueries({ queryKey: consentCountKey(tenantId) }),
    ]);
  };

  const limit = entitlements.data === undefined ? undefined : consentLimitState(entitlements.data);
  const limitNote: ReactNode =
    limit === undefined ? (
      entitlements.isError ? (
        <p className={styles.muted}>Could not check whether the contract allows third-party lead consent.</p>
      ) : null
    ) : limit === "off" ? (
      <p className={styles.line}>
        The contract does not allow third-party lead consent, so this list has no effect until it does.{" "}
        <Link to={paths.dealerLimits(tenantId)}>See Contract limits</Link>
      </p>
    ) : (
      <p className={styles.line}>
        {limit === "group" ? "The contract allows third-party lead consent." : "The contract allows third-party lead consent for some stores."} {twilioNote}
      </p>
    );

  const myId = operator?.id.toLowerCase();
  const addedWords = (source: ApprovedSource) =>
    `${formatDate(source.approvedAt)}, added by ${myId !== undefined && source.approvedBy.toLowerCase() === myId ? "you" : "staff"}`;

  const removeId = (source: ApprovedSource) => `${headingId}-remove-${source.leadSourceId}`;
  const columns: Column<ApprovedSource>[] = [
    { key: "name", header: "Lead source", rowHeader: true, cell: (s) => s.leadSourceName },
    { key: "added", header: "Added", cell: addedWords },
    { key: "reason", header: "Reason", cell: (s) => <span className={styles.multiline}>{s.reason}</span> },
    {
      key: "remove",
      header: "Remove",
      hideHeader: true,
      cell: (s) =>
        readOnly ? null : (
          <Button
            id={removeId(s)}
            variant="secondary"
            onClick={() => {
              setNotice(undefined);
              setRemoving(s);
            }}
          >
            Remove <span className={shared.visuallyHidden}>{s.leadSourceName}</span>
          </Button>
        ),
    },
  ];

  const approvedIds = new Set((approved.data ?? []).map((s) => s.leadSourceId.toLowerCase()));
  const choices = (available.data?.items ?? []).filter((s) => !approvedIds.has(s.id.toLowerCase()));

  const addArea = (): ReactNode => {
    if (readOnly || approved.data === undefined) return null;
    if (available.isPending) return <Spinner label="Loading the dealer's lead sources" />;
    if (available.isError) {
      return (
        <Banner
          tone="warn"
          title="The dealer's lead sources could not be loaded, so none can be added right now."
          action={{
            label: "Try again",
            onClick: () => {
              void available.refetch();
            },
          }}
        />
      );
    }
    if (available.data.total === 0) {
      return <p className={styles.line}>This dealer has no lead sources yet. A lead source appears here after the first lead arrives from it.</p>;
    }
    const cutShort = available.data.truncated
      ? `Only the first ${available.data.items.length.toLocaleString("en-US")} of the dealer's ${available.data.total.toLocaleString("en-US")} lead sources (by name) can be offered here. Ask engineering for one that is not listed.`
      : undefined;
    if (choices.length === 0) return <p className={styles.line}>{cutShort ?? "Every lead source of this dealer is already approved."}</p>;
    if (adding) {
      return (
        <AddLeadSource
          tenantId={tenantId}
          choices={choices}
          cutShort={cutShort}
          showTwilioNote={limit === "group" || limit === "someStores"}
          onClose={() => {
            setAdding(false);
            focusLater(addButtonId);
          }}
          onAdded={(name) => {
            setAdding(false);
            toast.show(`${name} was added to the approved lead sources.`);
            focusLater(headingId);
          }}
          onRefused={(message) => {
            setAdding(false);
            say(message);
            focusLater(headingId);
          }}
          refresh={refresh}
        />
      );
    }
    return (
      <div>
        <Button
          id={addButtonId}
          variant="secondary"
          onClick={() => {
            setNotice(undefined);
            setAdding(true);
          }}
        >
          Add a lead source
        </Button>
      </div>
    );
  };

  let list: ReactNode;
  if (approved.isPending) {
    list = <Spinner label="Loading the approved lead sources" />;
  } else if (approved.isError && approved.data === undefined) {
    list = (
      <ErrorState
        headingLevel={4}
        title="The approved lead sources could not be loaded."
        detail="Nothing was changed."
        onRetry={
          !(approved.error instanceof ApiError) || approved.error.status >= 500
            ? () => {
                void approved.refetch();
              }
            : undefined
        }
      />
    );
  } else {
    list = (
      <Table
        columns={columns}
        rows={approved.data}
        rowKey={(s) => s.id}
        caption="Approved lead sources"
        empty="No lead sources are approved."
      />
    );
  }

  return (
    <section className={styles.section}>
      <h3 id={headingId} tabIndex={-1} className={styles.heading}>
        Approved lead sources
      </h3>
      <p className={styles.muted}>
        Consent that arrives with a lead from one of these sources can count for the dealer's automated and marketing texts, while the contract allows it.
      </p>
      {limitNote}
      {/* Always present, so a notice below is announced when it appears. */}
      <span aria-live="polite" aria-atomic="true" className={shared.visuallyHidden} data-testid="lead-sources-announcer">
        {notice?.text ?? ""}
      </span>
      {notice !== undefined && <Banner key={notice.id} tone="warn" live={false} title={notice.text} />}
      {list}
      {addArea()}
      {removing !== undefined && !readOnly && (
        <RemoveLeadSource
          tenantId={tenantId}
          // The source as it was when Remove was pressed: its version is pinned, never taken from a later read (that would delete
          // someone else's newer approval without a 412).
          source={removing}
          showTwilioNote={limit === "group" || limit === "someStores"}
          onClose={() => {
            const id = removeId(removing);
            setRemoving(undefined);
            focusLater(id);
          }}
          onRemoved={() => {
            toast.show(`${removing.leadSourceName} was removed from the approved lead sources.`);
            setRemoving(undefined);
            focusLater(headingId);
          }}
          onRefused={(message) => {
            setRemoving(undefined);
            say(message);
            focusLater(headingId);
          }}
          refresh={refresh}
        />
      )}
    </section>
  );
}

interface AddLeadSourceProps {
  tenantId: string;
  choices: readonly { id: string; name: string; category: string; provider: string | null }[];
  /** Said when the server's list was cut short (it lists at most 500 sources, approved ones included). */
  cutShort: string | undefined;
  showTwilioNote: boolean;
  onClose: () => void;
  onAdded: (name: string) => void;
  /** Refused because the list was out of date (already approved): the panel closes and the page says `message`. */
  onRefused: (message: string) => void;
  refresh: () => Promise<void>;
}

function AddLeadSource({ tenantId, choices, cutShort, showTwilioNote, onClose, onAdded, onRefused, refresh }: AddLeadSourceProps) {
  const runOnce = useSingleFlight();
  const toast = useToast();
  const headingId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<AddValues>({ resolver: zodResolver(addSchema), defaultValues: { leadSourceId: "", reason: "" }, shouldFocusError: true });
  const reasonTyped = useWatch({ control, name: "reason" });
  useEffect(() => {
    headingRef.current?.focus();
  }, []);
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const isMounted = () => mounted.current;

  const add = useAppMutation({
    gcTime: 0, // the reason is free text
    mutationFn: async (variables: { leadSourceId: string; reason: string }, { api }) => {
      const { data, error, response } = await api.POST("/ops/tenants/{tenantId}/third-party-consent-sources", {
        params: { path: { tenantId } },
        body: variables,
      });
      if (data === undefined || !response.ok) throw toApiError(response, error);
      return data;
    },
    onSuccess: () => {
      void refresh();
    },
  });
  const busy = isSubmitting || add.isPending;

  const onSubmit = async (values: AddValues) => {
    await runOnce(async () => {
      try {
        const saved = await add.mutateAsync({ leadSourceId: values.leadSourceId, reason: values.reason.trim() });
        // The person left the tab meanwhile: the result is said by a toast.
        if (isMounted()) onAdded(saved.leadSourceName);
        else toast.show(`${saved.leadSourceName} was added to the approved lead sources.`);
      } catch (error) {
        if (isSessionEnded(error)) return;
        const failure = describeFailure(error, "add");
        if (failure === undefined) return;
        if (!isMounted()) {
          if (failure.refresh) void refresh();
          const name = choices.find((c) => c.id === values.leadSourceId)?.name ?? "The lead source";
          toast.show(
            error instanceof NetworkError || (error instanceof ApiError && error.status >= 500)
              ? `We could not confirm whether ${name} was added to the approved lead sources.`
              : failure.gone
                ? (failure.lines[0] ?? "")
                : `${name} was not added to the approved lead sources.`,
            { tone: "bad" },
          );
          return;
        }
        if (failure.refresh) void refresh();
        if (failure.gone) {
          onRefused(failure.lines[0] ?? "");
          return;
        }
        if (failure.reasonField !== undefined) {
          setError("reason", { type: "server", message: failure.reasonField });
          setFocus("reason");
        }
        setProblem((previous) => ({ lines: failure.lines, id: (previous?.id ?? 0) + 1 }));
      }
    });
  };

  return (
    <section aria-labelledby={headingId} className={styles.panel}>
      <h4 id={headingId} ref={headingRef} tabIndex={-1} className={styles.panelHeading}>
        Add an approved lead source
      </h4>
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={problem.id} tone="bad" title={problem.lines[0] ?? ""}>
            {problem.lines.slice(1).map((line, index) => (
              <p key={`${String(index)}-${line}`} className={styles.line}>
                {line}
              </p>
            ))}
          </Banner>
        </div>
      )}
      <form
        noValidate
        className={styles.form}
        onSubmit={(event) => {
          setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
        <Field
          label="Lead source"
          required
          help={cutShort === undefined ? "The dealer's lead sources that are not approved yet." : `The dealer's lead sources that are not approved yet. ${cutShort}`}
          error={errors.leadSourceId?.message}
        >
          <Select {...register("leadSourceId")}>
            <option value="">Choose a lead source</option>
            {choices.map((choice) => (
              <option key={choice.id} value={choice.id}>
                {choice.provider === null || choice.provider === "" ? choice.name : `${choice.name} (${choice.provider})`}
              </option>
            ))}
          </Select>
        </Field>
        <Field
          label="Reason"
          required
          help="The contract reference and the dealer's indemnity acknowledgement. It is kept in the record with your name."
          error={errors.reason?.message}
        >
          <TextArea {...register("reason")} />
        </Field>
        <CharacterCount value={reasonTyped} max={maxReasonLength} />
        {showTwilioNote && <p className={styles.note}>{twilioNote}</p>}
        <div className={styles.actions}>
          <Button type="submit" variant="primary" busy={busy}>
            Add lead source
          </Button>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
        </div>
      </form>
    </section>
  );
}

interface RemoveLeadSourceProps {
  tenantId: string;
  source: ApprovedSource;
  showTwilioNote: boolean;
  onClose: () => void;
  onRemoved: () => void;
  onRefused: (message: string) => void;
  refresh: () => Promise<void>;
}

function RemoveLeadSource({ tenantId, source, showTwilioNote, onClose, onRemoved, onRefused, refresh }: RemoveLeadSourceProps) {
  const runOnce = useSingleFlight();
  const toast = useToast();
  const formId = useId();
  const bannerRef = useRef<HTMLDivElement>(null);
  const [problem, setProblem] = useState<Problem | undefined>(undefined);
  const {
    register,
    handleSubmit,
    setError,
    setFocus,
    control,
    formState: { errors, isSubmitting },
  } = useForm<RemoveValues>({ resolver: zodResolver(removeSchema), defaultValues: { reason: "" }, shouldFocusError: true });
  const reasonTyped = useWatch({ control, name: "reason" });
  useEffect(() => {
    if (problem !== undefined) bannerRef.current?.focus();
  }, [problem]);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const isMounted = () => mounted.current;

  const remove = useAppMutation({
    gcTime: 0, // the reason is free text
    mutationFn: async (variables: { leadSourceId: string; reason: string; rowVersion: string }, { api }) => {
      const { error, response } = await api.DELETE("/ops/tenants/{tenantId}/third-party-consent-sources/{leadSourceId}", {
        params: {
          path: { tenantId, leadSourceId: variables.leadSourceId },
          query: { reason: variables.reason },
          header: ifMatchFromRowVersion(variables.rowVersion),
        },
      });
      if (!response.ok) throw toApiError(response, error);
    },
    onSuccess: () => {
      void refresh();
    },
  });
  const busy = isSubmitting || remove.isPending;

  const onSubmit = async (values: RemoveValues) => {
    await runOnce(async () => {
      try {
        await remove.mutateAsync({ leadSourceId: source.leadSourceId, reason: values.reason.trim(), rowVersion: source.rowVersion });
        // The person left the tab meanwhile: the result is said by a toast.
        if (isMounted()) onRemoved();
        else toast.show(`${source.leadSourceName} was removed from the approved lead sources.`);
      } catch (error) {
        if (isSessionEnded(error)) return;
        const failure = describeFailure(error, "remove");
        if (failure === undefined) return;
        if (!isMounted()) {
          if (failure.refresh) void refresh();
          toast.show(
            error instanceof NetworkError || (error instanceof ApiError && error.status >= 500)
              ? `We could not confirm whether ${source.leadSourceName} was removed from the approved lead sources.`
              : failure.gone
                ? (failure.lines[0] ?? "")
                : `${source.leadSourceName} was not removed from the approved lead sources.`,
            { tone: "bad" },
          );
          return;
        }
        if (failure.refresh) void refresh();
        if (failure.gone) {
          onRefused(failure.lines[0] ?? "");
          return;
        }
        if (failure.reasonField !== undefined) {
          setError("reason", { type: "server", message: failure.reasonField });
          setFocus("reason");
        }
        setProblem((previous) => ({ lines: failure.lines, id: (previous?.id ?? 0) + 1 }));
      }
    });
  };

  return (
    <Dialog
      title={`Remove ${source.leadSourceName}?`}
      description={removeEffect}
      onClose={onClose}
      busy={busy}
      footer={
        <>
          <Button variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button type="submit" form={formId} variant="danger" busy={busy}>
            Remove lead source
          </Button>
        </>
      }
    >
      {problem !== undefined && (
        <div ref={bannerRef} tabIndex={-1} className={styles.bannerWrap}>
          <Banner key={problem.id} tone="bad" title={problem.lines[0] ?? ""}>
            {problem.lines.slice(1).map((line, index) => (
              <p key={`${String(index)}-${line}`} className={styles.line}>
                {line}
              </p>
            ))}
          </Banner>
        </div>
      )}
      {showTwilioNote && <p className={styles.note}>{twilioNote}</p>}
      <form
        id={formId}
        noValidate
        className={styles.form}
        onSubmit={(event) => {
          setProblem(undefined);
          void handleSubmit(onSubmit)(event);
        }}
      >
        <Field label="Reason" required help="Why the source is removed. It is kept in the record with your name." error={errors.reason?.message}>
          <TextArea {...register("reason")} />
        </Field>
        <CharacterCount value={reasonTyped} max={maxReasonLength} />
      </form>
    </Dialog>
  );
}
