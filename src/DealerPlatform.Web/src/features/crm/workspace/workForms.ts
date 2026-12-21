import { z } from "zod";
import { storeInstant } from "../crmTime";
import { workspaceWords } from "./workspaceWords";

/**
 * The rules of the logging, task and appointment forms (Zod decides, never the inputs' `min`, `max` or `step`). A partly typed date or
 * time reads as "" (Task 8) and is asked for again in whole. Times are built only with `storeInstant` in the zone the form is in.
 */
const logWords = workspaceWords.log;
const taskWords = workspaceWords.tasks;
const appointmentWords = workspaceWords.appointments;

/** Field name to its first problem, for the form to show beside each field. */
export type FieldErrors<Field extends string> = Partial<Record<Field, string>>;

function firstErrors<Field extends string>(error: z.ZodError): FieldErrors<Field> {
  const found: FieldErrors<Field> = {};
  for (const issue of error.issues) {
    const field = issue.path[0];
    if (typeof field === "string" && !(field in found)) (found as Record<string, string>)[field] = issue.message;
  }
  return found;
}

/** The result of checking a form: its values ready to send, or a message per field. */
export type Checked<Value, Field extends string> = { ok: true; value: Value } | { ok: false; errors: FieldErrors<Field> };

function check<Value, Field extends string>(schema: z.ZodType<Value>, input: unknown): Checked<Value, Field> {
  const parsed = schema.safeParse(input);
  return parsed.success ? { ok: true, value: parsed.data } : { ok: false, errors: firstErrors<Field>(parsed.error) };
}

// Logging a call, note or visit.

export interface LogInput {
  kind: "Call" | "Note" | "Visit";
  direction: "Outbound" | "Inbound";
  outcome: string;
  minutes: string;
  body: string;
  when: "now" | "earlier";
  day: string;
  time: string;
}

export type LogField = "outcome" | "minutes" | "body" | "day" | "time";

export interface LogValue {
  direction: "Outbound" | "Inbound" | undefined;
  outcome: string | undefined;
  durationSeconds: number | undefined;
  body: string | undefined;
  /** undefined: just now (the server's clock decides). */
  occurredAt: string | undefined;
}

export function checkLog(input: LogInput, now: Date, zone: string): Checked<LogValue, LogField> {
  const schema = z
    .object({
      kind: z.enum(["Call", "Note", "Visit"]),
      direction: z.enum(["Outbound", "Inbound"]),
      outcome: z.string().trim().max(200, logWords.outcomeTooLong),
      minutes: z
        .string()
        .trim()
        .refine((v) => v === "" || (/^\d+$/.test(v) && Number(v) <= 1440), logWords.wholeMinutes),
      body: z.string().trim().max(10_000, logWords.textTooLong),
      when: z.enum(["now", "earlier"]),
      day: z.string(),
      time: z.string(),
    })
    .superRefine((v, ctx) => {
      if (v.kind === "Note" && v.body === "") ctx.addIssue({ code: "custom", path: ["body"], message: logWords.typeNote });
      if (v.when !== "earlier") return;
      if (v.day === "") ctx.addIssue({ code: "custom", path: ["day"], message: taskWords.wholeDate });
      if (v.time === "") ctx.addIssue({ code: "custom", path: ["time"], message: taskWords.wholeTime });
      if (v.day === "" || v.time === "") return;
      const at = storeInstant(v.day, v.time, zone);
      if (at === "") ctx.addIssue({ code: "custom", path: ["day"], message: taskWords.wholeDate });
      else if (Date.parse(at) > now.getTime()) ctx.addIssue({ code: "custom", path: ["time"], message: logWords.future });
    })
    .transform(
      (v): LogValue => ({
        direction: v.kind === "Call" ? v.direction : undefined,
        outcome: v.kind === "Call" && v.outcome !== "" ? v.outcome : undefined,
        durationSeconds: v.kind === "Call" && v.minutes !== "" ? Number(v.minutes) * 60 : undefined,
        body: v.body === "" ? undefined : v.body,
        occurredAt: v.when === "earlier" ? storeInstant(v.day, v.time, zone) : undefined,
      }),
    );
  return check<LogValue, LogField>(schema, input);
}

// Adding a task.

export interface TaskInput {
  title: string;
  day: string;
  time: string;
}

export type TaskField = "title" | "day" | "time";

/** A new task's title and due instant (in `zone`); a day before `today` (the zone's) is refused. */
export function checkTask(input: TaskInput, today: string, zone: string): Checked<{ title: string; dueAt: string }, TaskField> {
  const schema = z
    .object({
      title: z.string().trim().min(1, taskWords.typeTitle).max(200, taskWords.titleTooLong),
      day: z.string(),
      time: z.string(),
    })
    .superRefine((v, ctx) => {
      if (v.day === "") ctx.addIssue({ code: "custom", path: ["day"], message: taskWords.wholeDate });
      else if (v.day < today) ctx.addIssue({ code: "custom", path: ["day"], message: taskWords.pastDay });
      if (v.time === "") ctx.addIssue({ code: "custom", path: ["time"], message: taskWords.wholeTime });
    })
    .transform((v) => ({ title: v.title, dueAt: storeInstant(v.day, v.time, zone) }));
  return check<{ title: string; dueAt: string }, TaskField>(schema, input);
}

/** A completed task's outcome (optional, at most 200 characters); "" becomes undefined. */
export function checkOutcome(outcome: string): Checked<string | undefined, "outcome"> {
  const schema = z
    .object({ outcome: z.string().trim().max(200, taskWords.outcomeTooLong) })
    .transform((v) => (v.outcome === "" ? undefined : v.outcome));
  return check<string | undefined, "outcome">(schema, { outcome });
}

// Booking or moving an appointment.

export interface AppointmentInput {
  day: string;
  time: string;
  /** Minutes. */
  length: number;
  notes: string;
}

export type AppointmentField = "day" | "time" | "notes";

/**
 * An appointment's start and end (in `zone`) and notes. A start that has passed is refused when the day or time was chosen here
 * (`checkPast`); a move that keeps the day and time sends the original start instead (`original`), as the store's clock may not
 * round-trip it (the second 1:30 AM on the autumn change).
 */
export function checkAppointment(
  input: AppointmentInput,
  now: Date,
  zone: string,
  original: { day: string; time: string; start: string } | undefined,
): Checked<{ start: string; end: string; notes: string }, AppointmentField> {
  const untouched = original !== undefined && input.day === original.day && input.time === original.time;
  const schema = z
    .object({ day: z.string(), time: z.string(), length: z.number().int().min(1).max(480), notes: z.string().trim().max(500, appointmentWords.notesTooLong) })
    .superRefine((v, ctx) => {
      if (untouched) return;
      if (v.day === "") ctx.addIssue({ code: "custom", path: ["day"], message: appointmentWords.wholeDate });
      if (v.time === "") ctx.addIssue({ code: "custom", path: ["time"], message: appointmentWords.wholeTime });
      if (v.day === "" || v.time === "") return;
      const start = storeInstant(v.day, v.time, zone);
      if (start === "") ctx.addIssue({ code: "custom", path: ["day"], message: appointmentWords.wholeDate });
      else if (Date.parse(start) < now.getTime()) ctx.addIssue({ code: "custom", path: ["time"], message: appointmentWords.pastStart });
    })
    .transform((v) => {
      const start = untouched ? original.start : storeInstant(v.day, v.time, zone);
      return { start, end: new Date(Date.parse(start) + v.length * 60_000).toISOString(), notes: v.notes };
    });
  return check<{ start: string; end: string; notes: string }, AppointmentField>(schema, input);
}
