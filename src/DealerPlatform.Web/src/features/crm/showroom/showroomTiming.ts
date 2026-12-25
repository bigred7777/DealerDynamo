/**
 * How long a salesperson who was told that their customer waits has to come, before the visit may be handed to the next person up by
 * somebody who is not a manager (CRM return visits design 5.1). Counted by the page, from the first time they were told.
 */
export const HAND_OVER_WAIT_MS = 120_000;

/** The server calls a visit's salesperson at most once in this time (`ShowroomService.CallInterval`), so the page does not ask again. */
export const CALL_INTERVAL_MS = 60_000;
