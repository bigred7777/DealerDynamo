import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError, problemType } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { useAuth } from "../../../app/useAuth";
import { useSingleFlight } from "../../../app/useSingleFlight";
import { Banner, Button, Dialog } from "../../../ui";
import { crmKeys } from "../crmKeys";
import { crmErrorMessage, isUnclearOutcome } from "../crmProblems";
import { useReadAgain } from "../readAgain";
import { customerWords } from "./customerWords";
import { useRecordConsent } from "./customerWrites";

const words = customerWords.consent;

export interface ConsentDialogProps {
  customerId: string;
  channel: "Sms" | "Email";
  /** OptIn: "Record agreement". OptOut: "Asked to stop". */
  status: "OptIn" | "OptOut";
  /** The point as the server lists it (sent back as it is). */
  contactPoint: string;
  /** The point as the page shows it. */
  shown: string;
  onClose: () => void;
  /** Where focus goes when the dialog closes (the opener may be gone after the re-read). */
  returnFocusTo?: (() => HTMLElement | null | undefined) | undefined;
}

/**
 * Records what the customer told staff about one phone number or email address (design 5.2 dialogs: "record consent or asked to stop").
 * Agreement is recorded as verbal by the signed-in person (the server's rule); it lets people text the customer, never automated texts.
 * "Asked to stop" stops every message to the point at once. An agreement over an opt-out is refused by the server (`opted-out`): only the
 * customer can start messages again, and the page never offers a way around it.
 */
export function ConsentDialog({ customerId, channel, status, contactPoint, shown, onClose, returnFocusTo }: ConsentDialogProps) {
  const record = useRecordConsent();
  const queryClient = useQueryClient();
  const auth = useAuth();
  const runOnce = useSingleFlight();
  const again = useReadAgain();
  // `final`: nothing more to try here (the customer opted out, or the point is gone): the confirming button goes.
  const [refusal, setRefusal] = useState<{ title?: string | undefined; line: string; final: boolean } | undefined>(undefined);
  const agreeing = status === "OptIn";

  const busy = record.isPending || again.reading;

  const confirm = () =>
    runOnce(async () => {
      setRefusal(undefined);
      try {
        await record.mutateAsync({ id: customerId, channel, contactPoint, status });
        onClose();
      } catch (error) {
        if (isSessionEnded(error)) return;
        if (error instanceof ApiError && error.status === 409 && error.type === problemType("opted-out")) {
          // The customer opted out since the page was read: say so, and show the page as it is now.
          setRefusal({ line: words.onlyCustomer[channel], final: true });
          void queryClient.invalidateQueries({ queryKey: crmKeys.customer(customerId) });
          return;
        }
        if (error instanceof ApiError && error.status === 400) {
          setRefusal({ line: customerWords.points.gone, final: true });
          void queryClient.invalidateQueries({ queryKey: crmKeys.customer(customerId) });
          return;
        }
        if (isUnclearOutcome(error)) {
          // It may have been recorded: read the customer again and say so, rather than "Nothing was recorded."
          const answered = await again.record(crmKeys.customer(customerId));
          setRefusal({ title: words.unclear.title, line: answered ? words.unclear.next : words.unclear.notRead, final: false });
          return;
        }
        if (error instanceof ApiError && error.status === 403) void auth.refresh();
        setRefusal({ line: crmErrorMessage(error), final: false });
      }
    });

  return (
    <Dialog
      title={agreeing ? words.agreeTitle(channel) : words.stopTitle(channel)}
      description={agreeing ? words.agreeText[channel](shown) : words.stopText[channel](shown)}
      onClose={onClose}
      busy={busy}
      returnFocusTo={returnFocusTo}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} aria-disabled={busy ? true : undefined}>
            {customerWords.points.cancel}
          </Button>
          {refusal?.final !== true && (
            <Button variant={agreeing ? "primary" : "danger"} busy={busy} onClick={() => void confirm()}>
              {agreeing ? words.agreeConfirm : words.stopConfirm}
            </Button>
          )}
        </>
      }
    >
      {refusal !== undefined && (
        <Banner tone="bad" title={refusal.title ?? words.notRecorded}>
          <p>{refusal.line}</p>
        </Banner>
      )}
    </Dialog>
  );
}
