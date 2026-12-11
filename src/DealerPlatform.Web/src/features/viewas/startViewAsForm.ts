import { z } from "zod";
import { maxReasonLength } from "../../ui/CharacterCount/maxReasonLength";

/** The start's reason, as the server measures it: required, 1 to 500 characters after trimming (given back trimmed). */
export const startViewAsSchema = z.object({
  reason: z
    .string()
    .trim()
    .min(1, { error: "Enter a reason." })
    .max(maxReasonLength, { error: `Use ${String(maxReasonLength)} characters or fewer.` }),
});

export type StartViewAsValues = z.input<typeof startViewAsSchema>;
