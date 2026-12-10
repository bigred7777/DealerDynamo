import { z } from "zod";

/**
 * The "provider handles STOP replies" choice of a dealer's own Twilio connection, both directions spelled out (staff guide section 6.2,
 * "Duplicate STOP confirmations"; the server suppresses DealerDynamo's own STOP confirmation when it is set).
 */
export const stopReplyLabel = "Twilio already sends STOP replies for this account";

export const stopReplyOn = "Twilio answers STOP itself, and DealerDynamo sends no confirmation of its own. It still records every opt-out.";
export const stopReplyOff = "DealerDynamo sends its own STOP confirmation.";

/** Ticked while Twilio's own replies are off. */
export const tickedWrongly = "If you tick it while Twilio's own STOP replies are switched off, the customer gets no confirmation at all.";
/** Unticked while Twilio's own replies are on. */
export const untickedWrongly = "If you leave it unticked while Twilio's own STOP replies are switched on, the customer may get two confirmations, or Twilio may block ours.";

/** The setting now, in words. */
export function stopReplyWords(providerHandlesStopReply: boolean | null): string {
  return providerHandlesStopReply === true ? stopReplyOn : stopReplyOff;
}

/** A Twilio Account SID as the server accepts it for a dealer-owned connection: letters and digits, 2 to 64. */
export const accountSchema = z.object({
  accountSid: z
    .string()
    .trim()
    .regex(/^[A-Za-z0-9]{2,64}$/, { error: "Enter the Account SID: letters and digits only, as shown in the dealer's Twilio console." }),
  stopReplies: z.boolean(),
});
export type AccountValues = z.input<typeof accountSchema>;
