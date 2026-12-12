import { useEffect, useId, useRef, useState } from "react";
import { ApiError, NetworkError } from "../../../api/problem";
import { systemNow } from "../../../app/clock";
import { Banner, Button, Pill, Spinner } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { channelIncludedAnywhere } from "../../shared/contract";
import { ReadFailed } from "../ReadFailed";
import { useAdminArea } from "../area/AdminAreaContext";
import { useAdminOverview } from "../area/useAdminOverview";
import { useAdminQuery } from "../area/useAdminQuery";
import type { ContractCheck } from "../settings/adminSettingRows";
import { DealerKeysForm } from "./DealerKeysForm";
import { channelWord, viewAsKeysNote } from "./dealerKeyWords";
import { buildProviderCards, type AdminConnectionView, type ProviderCard, type ProviderSection } from "./providerCards";
import styles from "./ProvidersPage.module.css";

/**
 * Messaging providers (`/admin/providers`, and for staff viewing as the dealer): a card per channel. A managed channel says there are
 * no keys to enter; an own-account channel lists each of the dealer's connections with its state in words, the key's ending only,
 * who changed it last, and the last problem in the dealer's words, with "Enter keys" or "Replace keys" (`DealerKeysForm`).
 *
 * While staff view as the dealer (`canEnterKeys` false) there is no key button and no key form at all: the mockup's note stands in
 * their place. An open form is never closed by a read: its connection stays on the page as it was when opened, even if a read no
 * longer lists it.
 *
 * A managed channel that is not in the contract anywhere says so (the contract is read as the Onboarding page reads it); while the
 * contract is being read or could not be read, such a card claims neither.
 */
export function ProvidersPage({ now = systemNow }: ProvidersPageProps) {
  const area = useAdminArea();
  const overview = useAdminOverview();
  const list = useAdminQuery("/api/admin/connections", {});
  // Per visit in dealer mode, as the other pages that read the contract; view-as keeps the area's five minutes (each read is audited).
  const entitlements = useAdminQuery("/api/admin/entitlements", {}, area.mode === "dealer" ? { gcTime: 0 } : {});
  /** The open forms, each with its connection as it was when opened. */
  const [open, setOpen] = useState<Readonly<Record<string, AdminConnectionView>>>({});
  /**
   * Where focus goes once a form has closed (the person's own action): the section's button, or, when the section has no button (its
   * connection is switched off), its heading, or, when the section has gone, the card's heading. Cleared as soon as it is used, so a
   * button that appears later never takes focus by itself.
   */
  const [focusTarget, setFocusTarget] = useState<FocusTarget | undefined>(undefined);

  if (overview.data === undefined || list.data === undefined) {
    const failed = overview.data === undefined && overview.isError ? overview : list.data === undefined && list.isError ? list : undefined;
    if (failed !== undefined) {
      return <ReadFailed title="Your messaging providers could not be loaded" error={failed.error} onRetry={() => void failed.refetch()} />;
    }
    return (
      <div className={styles.loading}>
        <Spinner label="Loading your messaging providers" />
      </div>
    );
  }

  const storeIds = overview.data.rooftops.map((r) => r.rooftopId);
  const contract: ContractCheck =
    entitlements.data !== undefined
      ? { state: "known", included: (channel) => channelIncludedAnywhere(channel, entitlements.data, storeIds, now()) }
      : entitlements.isError
        ? { state: "failed" }
        : { state: "loading" };
  const cards = buildProviderCards(overview.data, list.data, Object.values(open), contract);
  const refreshFailed = list.isError || overview.isError;
  const refreshError = list.error ?? overview.error;
  const retryHelps = refreshError instanceof NetworkError || (refreshError instanceof ApiError && refreshError.status >= 500);
  const openForm = (connection: AdminConnectionView) => {
    setOpen((current) => ({ ...current, [connection.id]: connection }));
  };
  const closeForm = (id: string) => {
    const rest = Object.fromEntries(Object.entries(open).filter(([key]) => key !== id));
    setOpen(rest);
    // The page as it will be once the form has gone.
    const next = buildProviderCards(overview.data, list.data, Object.values(rest), contract);
    const card = next.find((c) => c.sections.some((s) => s.connection.id === id));
    const section = card?.sections.find((s) => s.connection.id === id);
    const channel = open[id]?.channel ?? "Sms";
    setFocusTarget(
      section === undefined ? { kind: "card", channel } : section.takesKeys && area.canEnterKeys ? { kind: "button", id } : { kind: "heading", id },
    );
  };
  const focused = () => {
    setFocusTarget(undefined);
  };

  return (
    <div className={styles.page}>
      <p className={styles.line}>Only administrators can see this page. Keys are encrypted when you save them and are never shown again.</p>
      {refreshFailed && (
        <Banner
          tone="warn"
          title="We could not refresh this page, so what it shows may be out of date."
          action={
            retryHelps
              ? {
                  label: "Try again",
                  onClick: () => {
                    void overview.refetch();
                    void list.refetch();
                  },
                }
              : undefined
          }
        />
      )}
      {cards.map((card) => (
        <ChannelCard
          key={card.channel}
          card={card}
          canEnterKeys={area.canEnterKeys}
          open={open}
          focusTarget={focusTarget}
          onFocused={focused}
          onOpen={openForm}
          onClose={closeForm}
        />
      ))}
    </div>
  );
}

export interface ProvidersPageProps {
  /** The clock for which contract periods are in effect (tests pass a fixed one). */
  now?: () => Date;
}

type FocusTarget = { kind: "button" | "heading"; id: string } | { kind: "card"; channel: string };

interface ChannelCardProps {
  card: ProviderCard;
  canEnterKeys: boolean;
  open: Readonly<Record<string, AdminConnectionView>>;
  focusTarget: FocusTarget | undefined;
  onFocused: () => void;
  onOpen: (connection: AdminConnectionView) => void;
  onClose: (id: string) => void;
}

function ChannelCard({ card, canEnterKeys, open, focusTarget, onFocused, onOpen, onClose }: ChannelCardProps) {
  const headingId = useId();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const focusHere = focusTarget?.kind === "card" && focusTarget.channel === card.channel;
  useEffect(() => {
    if (!focusHere) return;
    headingRef.current?.focus();
    onFocused();
  }, [focusHere, onFocused]);
  const sectionFocus = (id: string) => (focusTarget !== undefined && focusTarget.kind !== "card" && focusTarget.id === id ? focusTarget.kind : undefined);
  return (
    <section aria-labelledby={headingId} className={styles.card}>
      <div className={styles.cardHeader}>
        <h2 id={headingId} ref={headingRef} tabIndex={-1} className={styles.heading}>
          {card.heading}
        </h2>
        {card.pill !== undefined && <Pill tone={card.pill.tone}>{card.pill.words}</Pill>}
      </div>
      {card.lines.map((line) => (
        <p key={line} className={styles.line}>
          {line}
        </p>
      ))}
      {card.sections.map((section) => (
        <ConnectionSection
          key={section.connection.id}
          section={section}
          channel={channelWord(card.provider)}
          canEnterKeys={canEnterKeys}
          opened={open[section.connection.id]}
          focus={sectionFocus(section.connection.id)}
          onFocused={onFocused}
          onOpen={onOpen}
          onClose={onClose}
        />
      ))}
    </section>
  );
}

interface ConnectionSectionProps {
  section: ProviderSection;
  channel: string;
  canEnterKeys: boolean;
  opened: AdminConnectionView | undefined;
  /** Take focus on the button or, when there is none, the heading; then report it used. */
  focus: "button" | "heading" | undefined;
  onFocused: () => void;
  onOpen: (connection: AdminConnectionView) => void;
  onClose: (id: string) => void;
}

function ConnectionSection({ section, channel, canEnterKeys, opened, focus, onFocused, onOpen, onClose }: ConnectionSectionProps) {
  const headingId = useId();
  const buttonRef = useRef<HTMLButtonElement>(null);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const { connection, problem } = section;
  useEffect(() => {
    if (focus === undefined) return;
    (buttonRef.current ?? headingRef.current)?.focus();
    // Used either way: nothing keeps waiting for a button to appear.
    onFocused();
  }, [focus, onFocused]);
  const action = connection.secretHint === null ? "Enter keys" : "Replace keys";
  return (
    // Several sections can share a name across cards: a named group, not a landmark.
    <div role="group" aria-labelledby={headingId} className={styles.section}>
      <div className={styles.sectionHeader}>
        <h3 id={headingId} ref={headingRef} tabIndex={-1} className={styles.sectionHeading}>
          {section.name}
        </h3>
        <Pill tone={section.pill.tone}>{section.pill.words}</Pill>
      </div>
      <p className={styles.line}>DealerDynamo set up this connection.</p>
      <p className={styles.line}>{section.keyLine}</p>
      {section.changedLine !== undefined && <p className={styles.muted}>{section.changedLine}</p>}
      {/* While its form is open, the form says the refusal: the stored problem (a re-read shows it) is not said twice. */}
      {problem !== undefined && opened === undefined && (
        <div className={styles.problem}>
          {problem.lead !== undefined && <p className={styles.line}>{problem.lead}</p>}
          <p className={styles.line}>{`${problem.words.title} ${problem.words.todo}`}</p>
          <p className={styles.muted}>{`Code for support: ${problem.code}`}</p>
        </div>
      )}
      {section.disabledLine !== undefined && <p className={styles.line}>{section.disabledLine}</p>}
      {(section.takesKeys || opened !== undefined) &&
        (!canEnterKeys ? (
          <p className={styles.note}>{viewAsKeysNote}</p>
        ) : opened !== undefined ? (
          <DealerKeysForm
            connection={opened}
            sectionName={section.name}
            onDone={() => {
              onClose(connection.id);
            }}
          />
        ) : (
          <div className={styles.actions}>
            <Button
              ref={buttonRef}
              variant="secondary"
              onClick={() => {
                onOpen(connection);
              }}
            >
              {action} <span className={shared.visuallyHidden}>{`for ${channel}, ${section.name}`}</span>
            </Button>
          </div>
        ))}
    </div>
  );
}
