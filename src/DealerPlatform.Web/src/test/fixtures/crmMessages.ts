import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { problemResponse } from "../handlers";
import type { Customer360, CustomersState } from "./crmCustomers";

/**
 * The customer's history and writing to the customer, for the CRM fake (Task 11), typed from the generated schema and answering as the
 * server does (`ActivityEndpoints.TimelineAsync`, `MessageEndpoints.SendAsync` with `MessageService.QueueAsync`, the sending templates
 * look-up): the timeline newest first in pages with a `{at}_{id}` cursor; templates of a store and channel for `lead.write` holders; a
 * send checked in the server's order (fields, store, the customer's own point, lead, template, sender address, consent by point for the
 * whole dealership, bounce, quiet hours) and, when queued, a Queued message at the top of the history. Every value is made up.
 */
type Schemas = components["schemas"];
type MeRooftop = Schemas["MeRooftop"];
export type TimelineItem = Schemas["TimelineItem"];
export type SendingTemplate = Schemas["SendingTemplate"];
type Channel = "Sms" | "Email";

/** One send the fake answered: the store, and the body as sent (tests check it; it is made up). */
export interface SendRequest {
  customerId: string;
  body: Schemas["MessageSendRequest"];
}

export interface SendRefusal {
  status: number;
  slug: string;
  title?: string | undefined;
  /** Extra problem members (`notBefore`, `reason`, `errors`). */
  extensions?: Record<string, unknown> | undefined;
  /** How many sends it answers (default 1). */
  times?: number | undefined;
  /** Answer with a plain text body, not a problem document (as a gateway or proxy does). */
  raw?: boolean | undefined;
}

export interface MessagesState {
  /** The history by customer id (lower-case), newest first. */
  timeline: Record<string, TimelineItem[]>;
  /** Templates by store id (lower-case), both channels. */
  templates: Record<string, SendingTemplate[]>;
  /** The channels each store has a sender address for (store id lower-case). A store not listed has both. */
  senders: Record<string, Channel[]>;
  /** Texts are refused for quiet hours until this instant (UTC), when set. */
  quietUntil?: string | undefined;
  /** The next sends answer this problem, before any check. */
  refuseSend?: SendRefusal | undefined;
  /** A send with no answer at all (the connection dropped): the request reaches the fake, the browser sees a network error. */
  dropSend?: boolean | undefined;
  /** Who is signed in: their name on the messages they send. */
  senderName: string;
  /** How many history pages were read (a re-read counts). */
  timelineReads: number;
  /** Every templates read: its store and channel. */
  templateReads: { rooftopId: string; channel: string }[];
  /** The next history reads answer this problem (a 5xx is retried by the app twice: give 3 to fail a whole read). */
  failTimeline?: { status: number; slug: string; times: number } | undefined;
}

/** A timeline row: `type` Message or Activity, everything else null unless given. */
export function timelineItem(overrides: Partial<TimelineItem> & Pick<TimelineItem, "type" | "id" | "at">): TimelineItem {
  return {
    kind: null,
    direction: null,
    outcome: null,
    durationSeconds: null,
    body: null,
    userId: null,
    leadId: null,
    opportunityId: null,
    conversationId: null,
    channel: null,
    subject: null,
    deliveryStatus: null,
    userDisplayName: null,
    ...overrides,
  };
}

const tooLong = { Sms: 1600, Email: 100_000 } as const;
const mergeField = /\{\{\s*([^}]*?)\s*\}\}/g;
const knownFields = new Set(
  ["customer.firstName", "customer.lastName", "salesperson.name", "salesperson.email", "rooftop.name", "rooftop.phone", "vehicle.year", "vehicle.make", "vehicle.model", "appointment.start"].map(
    (f) => f.toLowerCase(),
  ),
);
const unknownFields = (text: string | null | undefined) => [...(text ?? "").matchAll(mergeField)].map((m) => m[1] ?? "").filter((f) => !knownFields.has(f.toLowerCase()));
const normalizePhone = (raw: string) => {
  const digits = raw.replace(/\D/g, "");
  return digits.length === 10 ? `+1${digits}` : digits.length === 11 && digits.startsWith("1") ? `+${digits}` : null;
};
const normalizeEmail = (raw: string) => (raw.includes("@") ? raw.trim().toLowerCase() : null);
const invalid = (errors: Record<string, string>) => problemResponse(400, "validation-failed", "The request is not valid.", { errors });

export interface MessageHandlerOptions {
  stores: () => MeRooftop[];
  customers: CustomersState;
  /** The latest consent of a point for the whole dealership, as the customer read shows it. */
  consentOf: (channel: Channel, point: string, customer: Customer360) => "OptIn" | "OptOut" | undefined;
  now: () => string;
  hold: (request: Request) => Promise<void>;
  /** A new id for a queued message. */
  nextId: () => string;
}

export function messageHandlers(state: MessagesState, sends: SendRequest[], options: MessageHandlerOptions): HttpHandler[] {
  const { stores, customers, consentOf, now, hold, nextId } = options;
  const find = (id: string) => customers.customers.find((c) => c.id.toLowerCase() === id.toLowerCase());
  const writeStores = () => stores().filter((s) => s.permissions.includes("lead.write"));

  return [
    http.get("/api/customers/:id/timeline", async ({ request, params }) => {
      await hold(request);
      const id = String(params["id"]);
      state.timelineReads += 1;
      const failing = state.failTimeline;
      if (failing !== undefined && failing.times > 0) {
        failing.times -= 1;
        return problemResponse(failing.status, failing.slug, "Refused.");
      }
      if (find(id) === undefined) return problemResponse(404, "not-found", "The customer was not found.");
      const url = new URL(request.url);
      const take = Number(url.searchParams.get("take") ?? "50");
      if (!(take >= 1 && take <= 100)) return invalid({ take: "Must be between 1 and 100." });
      const all = state.timeline[id.toLowerCase()] ?? [];
      const before = url.searchParams.get("before");
      let start = 0;
      if (before !== null) {
        const cut = /^(.+)_([0-9a-f-]{36})$/i.exec(before);
        if (cut === null) return invalid({ before: "Must be an ISO-8601 timestamp, or a nextBefore cursor from a previous page." });
        start = all.findIndex((item) => item.id.toLowerCase() === (cut[2] ?? "").toLowerCase()) + 1;
      }
      const items = all.slice(start, start + take);
      const last = items.at(-1);
      const more = start + take < all.length && last !== undefined;
      return HttpResponse.json({ items, nextBefore: more ? `${last.at}_${last.id}` : null });
    }),

    http.get("/api/crm/sending-templates", async ({ request }) => {
      await hold(request);
      const url = new URL(request.url);
      state.templateReads.push({ rooftopId: url.searchParams.get("rooftopId") ?? "", channel: url.searchParams.get("channel") ?? "" });
      if (writeStores().length === 0) return problemResponse(403, "forbidden", "Access denied.");
      const store = (url.searchParams.get("rooftopId") ?? "").toLowerCase();
      const channel = url.searchParams.get("channel");
      if (channel !== "Sms" && channel !== "Email") return invalid({ channel: "Must be Sms or Email." });
      if (!writeStores().some((s) => s.rooftopId.toLowerCase() === store)) return problemResponse(404, "not-found", "Not found.");
      return HttpResponse.json((state.templates[store] ?? []).filter((t) => t.channel === channel));
    }),

    http.post("/api/customers/:id/messages", async ({ request, params }) => {
      await hold(request);
      const id = String(params["id"]);
      const body = (await request.json()) as Schemas["MessageSendRequest"];
      sends.push({ customerId: id, body });
      if (state.dropSend === true) return HttpResponse.error();
      const refusal = state.refuseSend;
      if (refusal !== undefined && (refusal.times ?? 1) > 0) {
        refusal.times = (refusal.times ?? 1) - 1;
        if (refusal.times === 0) state.refuseSend = undefined;
        if (refusal.raw === true) return new HttpResponse("Bad gateway", { status: refusal.status, headers: { "Content-Type": "text/plain" } });
        return problemResponse(refusal.status, refusal.slug, refusal.title ?? "Refused.", refusal.extensions);
      }
      const channel = body.channel;
      if (channel !== "Sms" && channel !== "Email") return invalid({ channel: "Must be Sms or Email." });
      if (typeof body.rooftopId !== "string") return invalid({ rooftopId: "Required." });
      const point = channel === "Sms" ? normalizePhone(body.contactPoint ?? "") : normalizeEmail(body.contactPoint ?? "");
      const errors: Record<string, string> = {};
      if (point === null) errors["contactPoint"] = channel === "Sms" ? "Not a valid phone number." : "Not a valid email address.";
      const hasBody = typeof body.body === "string" && body.body !== "";
      if ((body.templateId == null) === !hasBody) errors["body"] = "Give either templateId or body.";
      else if (hasBody && (body.body?.length ?? 0) > tooLong[channel]) errors["body"] = `At most ${String(tooLong[channel])} characters.`;
      else if (unknownFields(body.body).length > 0) errors["body"] = `Unknown merge fields: ${unknownFields(body.body).join(", ")}`;
      if (channel === "Sms" && body.subject != null) errors["subject"] = "An SMS has no subject.";
      else if ((body.subject?.length ?? 0) > 200) errors["subject"] = "At most 200 characters.";
      if (Object.keys(errors).length > 0) return invalid(errors);
      const store = body.rooftopId.toLowerCase();
      if (!writeStores().some((s) => s.rooftopId.toLowerCase() === store)) return problemResponse(404, "not-found", "The customer or rooftop was not found.");
      const customer = find(id);
      if (customer === undefined) return problemResponse(404, "not-found", "The customer or rooftop was not found.");
      const owned = channel === "Sms" ? customer.phones.find((p) => p.number === point) : customer.emails.find((e) => e.address === point);
      if (owned === undefined || point === null) {
        return invalid({ contactPoint: channel === "Sms" ? "Not one of the customer's phone numbers." : "Not one of the customer's email addresses." });
      }
      if (body.leadId != null && !customer.leads.some((l) => l.id.toLowerCase() === body.leadId?.toLowerCase() && l.rooftopId.toLowerCase() === store)) {
        return invalid({ leadId: "No such lead for this customer at this rooftop." });
      }
      let template: SendingTemplate | undefined;
      if (body.templateId != null) {
        template = (state.templates[store] ?? []).find((t) => t.id.toLowerCase() === body.templateId?.toLowerCase());
        if (template === undefined) return invalid({ templateId: "No such template." });
        if (template.channel !== channel) return invalid({ templateId: `The template is for ${template.channel}.` });
      }
      if (!(state.senders[store] ?? ["Sms", "Email"]).includes(channel)) {
        return problemResponse(409, "no-sender-address", "The rooftop has no sender address for this channel.");
      }
      const consent = consentOf(channel, point, customer);
      const denied = (reason: string) =>
        problemResponse(409, reason, "The recipient's consent does not allow this message.", { reason });
      if (channel === "Sms" && consent !== "OptIn") return denied("sms-no-optin");
      if (channel === "Email" && consent === "OptOut") return denied("email-opted-out");
      if (channel === "Email" && "undeliverableAt" in owned && owned.undeliverableAt !== null) return denied("email-undeliverable");
      if (channel === "Sms" && state.quietUntil !== undefined) {
        return problemResponse(409, "quiet-hours", "It is outside the allowed sending hours for this recipient.", { notBefore: state.quietUntil });
      }
      const messageId = nextId();
      const conversationId = nextId();
      const queued = timelineItem({
        type: "Message",
        id: messageId,
        at: now(),
        direction: "Outbound",
        channel,
        subject: channel === "Email" ? (body.subject ?? template?.subject ?? null) : null,
        body: template?.body ?? body.body ?? "",
        deliveryStatus: "Queued",
        conversationId,
        leadId: body.leadId ?? null,
        userDisplayName: state.senderName,
      });
      (state.timeline[id.toLowerCase()] ??= []).unshift(queued);
      return HttpResponse.json({ messageId, conversationId }, { status: 202 });
    }),
  ];
}
