import { describe, expect, it } from "vitest";
import { ApiError, NetworkError } from "../../../api/problem";
import { heldLimits } from "../../../test/crmShowroomPage";
import { isUnclearOutcome } from "../crmProblems";
import { withinWriteLimit } from "./writeLimit";

/** The time limit of a Showroom write (final review of the return visits work, B I2). */
describe("withinWriteLimit", () => {
  it("Gives_the_answer_and_a_refusal_as_they_are", async () => {
    await expect(withinWriteLimit(() => Promise.resolve("done"))).resolves.toBe("done");
    const refusal = new ApiError(409, "Refused.");
    await expect(withinWriteLimit(() => Promise.reject(refusal))).rejects.toBe(refusal);
  });

  it("Ends_a_write_that_does_not_listen_to_the_signal_as_an_unclear_outcome", async () => {
    const limits = heldLimits();
    let given: AbortSignal | undefined;
    const write = withinWriteLimit((signal) => {
      given = signal;
      return new Promise<never>(() => undefined);
    }).catch((error: unknown) => error);
    limits.pass();
    const error = await write;
    expect(error).toBeInstanceOf(NetworkError);
    expect(isUnclearOutcome(error)).toBe(true);
    expect(given?.aborted).toBe(true);
    expect(limits.ms).toEqual([30_000]);
  });

  it("An_answer_cut_off_while_it_was_read_is_unclear_too", async () => {
    const limits = heldLimits();
    const write = withinWriteLimit(
      (signal) =>
        new Promise<never>((_resolve, reject) => {
          signal.addEventListener("abort", () => {
            reject(signal.reason as Error);
          });
        }),
    ).catch((error: unknown) => error);
    limits.pass();
    expect(isUnclearOutcome(await write)).toBe(true);
  });
});
