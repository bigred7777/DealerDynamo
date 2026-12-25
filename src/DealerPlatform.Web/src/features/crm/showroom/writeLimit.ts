import { ApiError, NetworkError } from "../../../api/problem";
import { isSessionEnded } from "../../../api/queryClient";
import { SHOWROOM_WRITE_LIMIT_MS } from "./showroomTiming";

/**
 * Runs one write of the Showroom with its time limit. While a write is under way nothing else can be saved at the store, so one that is
 * never answered (a connection that died without saying so) must end some time. It then fails as an answer that never came does: nobody can
 * say whether it was done. `write` passes the signal on with its request. What it waits for before that (the antiforgery token) does not
 * listen to the signal, so the limit is raced as well; a request made after it is not sent.
 */
export async function withinWriteLimit<T>(write: (signal: AbortSignal) => Promise<T>): Promise<T> {
  const signal = AbortSignal.timeout(SHOWROOM_WRITE_LIMIT_MS);
  let stop = () => {};
  const limit = new Promise<never>((_resolve, reject) => {
    stop = () => {
      reject(new NetworkError(signal.reason));
    };
    signal.addEventListener("abort", stop, { once: true });
  });
  try {
    return await Promise.race([write(signal), limit]);
  } catch (error) {
    // Cut off while the answer was being read, the error is the signal's own.
    if (signal.aborted && !(error instanceof ApiError) && !isSessionEnded(error)) throw new NetworkError(error);
    throw error;
  } finally {
    signal.removeEventListener("abort", stop);
  }
}
