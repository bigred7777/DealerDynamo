import { http, HttpResponse, type HttpHandler } from "msw";
import type { components } from "../../api/schema";
import { emailMessages, emailProblem, nameProblem, serverTrim } from "../../features/admin/people/personRules";
import { problemResponse } from "../handlers";
import { fakePersonId, peopleRoles, type FakePeople, type PersonFixture } from "./people";

type AdminHistory = components["schemas"]["AdminHistoryView"];
type HistoryRoles = components["schemas"]["AdminHistoryRolesView"];
type Rooftop = { rooftopId: string; name: string };

/** The test controls of the fake's People writes. */
export interface PeopleWriteControls {
  /** The next invitation email (invite, send again, invite again) is not sent: invite answers `invitationSent: false`, the others 502. */
  failNextInvitationEmail: () => void;
  /**
   * The next People write that passes validation answers this problem before changing anything (as the server's lock, caller re-check or
   * last-administrator invariant would: 503 `service-unavailable`, 403, 409 `last-administrator`, which cannot be reached otherwise).
   */
  refuseNextPeopleWrite: (status: number, slug: string, title?: string) => void;
  /** `count` invitation emails were already sent in this hour's window (it starts now if none was open). */
  spendInvitationEmails: (count: number) => void;
  /** The next security notice (a two-factor reset's email) is not sent: the reset stands and answers `noticeSent: false`. */
  failNextSecurityNotice: () => void;
  /** `count` two-factor resets were already made in this hour's window (it starts now if none was open). */
  spendTwoFactorResets: (count: number) => void;
  /** The ids of the people whose two-factor was reset, oldest first. */
  twoFactorResets: () => readonly string[];
}

export interface PeopleWriteContext {
  /** The fake's request pipeline for `/api/admin` (undefined: not this fake's; a Response: refused; else passed). */
  pipeline: (request: Request) => Promise<Response | object | undefined>;
  people: FakePeople;
  rooftops: () => readonly Rooftop[];
  now: () => Date;
  /** Whether a dealership administrator calls (the list's `isYou`). */
  dealerAdmin: () => boolean;
  addHistory: (row: Partial<AdminHistory>) => void;
}

/** `PeopleInvitationLimit`: 20 invitation emails per dealership in a fixed one-hour window; a refused hit counts but never extends it. */
const limit = 20;
/** `PeopleResetLimit`: 10 two-factor resets per dealership in its own fixed one-hour window, counted after every refusal. */
const resetLimit = 10;
const windowMs = 60 * 60_000;
const invitationLifeMs = 7 * 24 * 60 * 60_000;
const guid = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;

const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const invalid = (errors: Record<string, string>) =>
  problemResponse(400, "validation-failed", "The request is not valid.", { detail: "One or more fields are invalid.", errors });
const notFound = () => problemResponse(404, "not-found", "The person was not found.");
const cannotChangeYourself = (detail: string) =>
  problemResponse(409, "cannot-change-yourself", "You cannot do this to yourself.", { detail });
const lastAdministrator = () =>
  problemResponse(409, "last-administrator", "Your dealership needs at least one active administrator.", {
    detail: "Make someone else an administrator first.",
  });

/** Characters an unquoted address may hold besides letters and digits (RFC 5322 atext); anything else the server's parser refuses or rewrites. */
const atext = /^[A-Za-z0-9!#$%&'*+/=?^_`{|}~\u0080-\uffff-]+$/u;

/** One part of an IPv4 address as .NET's `IPAddress.TryParse` reads it (decimal, octal with a leading 0, hex with 0x), or NaN. */
function ipPart(part: string): number {
  if (/^0x[0-9a-f]+$/i.test(part)) return parseInt(part.slice(2), 16);
  if (/^0[0-7]*$/.test(part)) return parseInt(part, 8);
  if (/^[1-9][0-9]*$/.test(part)) return Number(part);
  return Number.NaN;
}

/** Whether .NET reads `domain` as an IP address: IPv6 (any colon; its address parser refuses one in a domain anyway) or IPv4 in 1 to 4 parts. */
function readsAsIp(domain: string): boolean {
  if (domain.includes(":")) return true;
  const parts = domain.split(".");
  if (parts.length > 4) return false;
  const values = parts.map(ipPart);
  if (values.some((v) => Number.isNaN(v))) return false;
  const last = values.at(-1) ?? 0;
  const lastMax = 2 ** (8 * (5 - parts.length)) - 1;
  return values.slice(0, -1).every((v) => v <= 255) && last <= lastMax;
}

/**
 * The server's address rule beyond the page's own (`emailProblem`, which is never stricter than the server, so it lets some through):
 * a domain .NET reads as an IP address, and a dot-atom with an empty part or a character outside atext. The server's message.
 */
function serverEmailProblem(email: string): string | undefined {
  const own = emailProblem(email);
  if (own !== undefined) return own;
  const at = email.indexOf("@");
  const local = email.slice(0, at);
  const domain = email.slice(at + 1);
  const dotAtom = (text: string) => text.split(".").every((part) => atext.test(part));
  if (readsAsIp(domain) || !dotAtom(local) || !dotAtom(domain)) return emailMessages.invalid;
  return undefined;
}

/** Whether the person accepted their invitation once: Active, or Deactivated after joining (not a withdrawn invitation). */
export function joined(person: PersonFixture): boolean {
  return person.state === "Active" || (person.state === "Deactivated" && !person.invitationWithdrawn);
}

interface Assignment {
  rooftopId?: unknown;
  roleIds?: unknown;
}

/**
 * The fake's People writes (`POST /api/admin/people`, `PUT /api/admin/people/{id}`, `POST .../invitation`, `.../deactivate`,
 * `.../reactivate`, `.../two-factor-reset`), in the server's order of checks (`AdminEndpoints.PeopleWrites`): the pipeline (antiforgery, view-as refused, the
 * administrator filter), the body's validation with the server's sentences, then what the server checks under its lock, then the change,
 * its history rows and the invitation email. Never more permissive than the server: what it accepts, the server accepts (addresses: the
 * page's rule plus `serverEmailProblem`, which refuses at least what the server refuses; it may refuse a few odd addresses the server
 * would take). Roles the options do not list are kept on a change, as the server leaves them.
 */
export function peopleWriteHandlers(ctx: PeopleWriteContext): { handlers: HttpHandler[]; controls: PeopleWriteControls } {
  let failEmail = false;
  let refusal: { status: number; slug: string; title: string } | undefined;
  let window: { start: number; count: number } | undefined;
  let failNotice = false;
  let resetWindow: { start: number; count: number } | undefined;
  const resets: string[] = [];

  const nowMs = () => ctx.now().getTime();
  const find = (id: string) => ctx.people.people().find((p) => same(p.id, id));
  const view = (person: PersonFixture) => ({ ...person, isYou: ctx.dealerAdmin() && same(person.id, ctx.people.youId) });
  const sendEmail = () => {
    const sent = !failEmail;
    failEmail = false;
    return sent;
  };
  /** A hit of the hourly limit, counted only once every other check has passed; undefined when allowed. */
  const hit = (): Response | undefined => {
    if (window === undefined || nowMs() >= window.start + windowMs) window = { start: nowMs(), count: 0 };
    window.count += 1;
    if (window.count <= limit) return undefined;
    const retryAfter = Math.max(1, Math.ceil((window.start + windowMs - nowMs()) / 1000));
    return problemResponse(
      429,
      "rate-limited",
      "Too many invitations. Try again later.",
      { detail: `A dealership can send at most ${String(limit)} invitations an hour.` },
      { "Retry-After": String(retryAfter) },
    );
  };
  /** A hit of the hourly two-factor reset limit, counted only once every other check has passed; undefined when allowed. */
  const resetHit = (): Response | undefined => {
    if (resetWindow === undefined || nowMs() >= resetWindow.start + windowMs) resetWindow = { start: nowMs(), count: 0 };
    resetWindow.count += 1;
    if (resetWindow.count <= resetLimit) return undefined;
    const retryAfter = Math.max(1, Math.ceil((resetWindow.start + windowMs - nowMs()) / 1000));
    return problemResponse(
      429,
      "rate-limited",
      "Too many two-factor resets. Try again later.",
      { detail: `A dealership can reset two-factor at most ${String(resetLimit)} times an hour.` },
      { "Retry-After": String(retryAfter) },
    );
  };
  const takeRefusal = (): Response | undefined => {
    if (refusal === undefined) return undefined;
    const { status, slug, title } = refusal;
    refusal = undefined;
    return problemResponse(status, slug, title);
  };

  /** Stores by name then id (the People order) and roles in template order: how the audit keeps role names. */
  const storeOrder = () =>
    [...ctx.rooftops()].sort((a, b) =>
      a.name < b.name ? -1 : a.name > b.name ? 1 : a.rooftopId.toLowerCase() < b.rooftopId.toLowerCase() ? -1 : 1,
    );
  const auditStores = (stores: PersonFixture["stores"]): HistoryRoles[] =>
    storeOrder().flatMap((r) => {
      const ids = stores.find((s) => same(s.rooftopId, r.rooftopId))?.roleIds ?? [];
      const roles = peopleRoles.filter((role) => ids.some((id) => same(id, role.id))).map((role) => role.name);
      return roles.length === 0 ? [] : [{ rooftopId: r.rooftopId, roles }];
    });
  const record = (person: PersonFixture, action: string, extra: Partial<NonNullable<AdminHistory["person"]>> = {}) => {
    ctx.addHistory({
      what: "Person",
      action,
      entityType: "User",
      rooftopId: null,
      settingKey: null,
      person: { personId: person.id, personName: person.displayName, before: null, after: null, administrator: null, ...extra },
    });
  };

  /** `ValidAssignments`: the stores and roles asked for, or the first error under `assignments` (U3 included). */
  function assignments(raw: unknown, administrator: boolean, errors: Record<string, string>): PersonFixture["stores"] {
    const add = (message: string) => {
      errors["assignments"] ??= message;
    };
    const result: PersonFixture["stores"] = [];
    const list: unknown[] = Array.isArray(raw) ? raw : [];
    for (const item of list as (Assignment | null)[]) {
      const rooftopId = typeof item?.rooftopId === "string" ? item.rooftopId : "";
      const store = ctx.rooftops().find((r) => same(r.rooftopId, rooftopId));
      if (item === null || store === undefined) {
        add("A store is not one of this dealership's stores.");
        continue;
      }
      if (result.some((s) => same(s.rooftopId, store.rooftopId))) add("List each store at most once.");
      const ids: unknown[] = Array.isArray(item.roleIds) ? item.roleIds : [];
      const roleIds: string[] = [];
      for (const id of ids) {
        const role = peopleRoles.find((r) => typeof id === "string" && same(r.id, id));
        if (role === undefined) add("A role is not one of the roles this dealership can assign.");
        else if (!roleIds.includes(role.id)) roleIds.push(role.id);
      }
      if (roleIds.length > 0)
        result.push({ rooftopId: store.rooftopId, roleIds: peopleRoles.map((r) => r.id).filter((id) => roleIds.includes(id)) });
    }
    if (errors["assignments"] === undefined && !administrator && result.length === 0) {
      add("Make the person an administrator or give them at least one role at a store.");
    }
    return result;
  }

  const sameStores = (a: PersonFixture["stores"], b: PersonFixture["stores"]) =>
    JSON.stringify(auditStores(a)) === JSON.stringify(auditStores(b));
  const activeAdministrators = () => ctx.people.people().filter((p) => p.state === "Active" && p.isAdministrator).length;

  const write = (method: "post" | "put", path: string, answer: (request: Request, id: string) => Response | Promise<Response>) =>
    http[method](path, async ({ request, params }) => {
      const passed = await ctx.pipeline(request);
      if (passed === undefined || passed instanceof Response) return passed;
      const id = typeof params["id"] === "string" ? params["id"] : "";
      // The route's {id:guid} constraint: anything else is no route at all.
      if (path.includes(":id") && !guid.test(id)) return notFound();
      return answer(request, id);
    });

  const handlers: HttpHandler[] = [
    write("post", "/api/admin/people", async (request) => {
      const body = (await request.json()) as { email?: unknown; displayName?: unknown; administrator?: unknown; assignments?: unknown };
      const errors: Record<string, string> = {};
      const email = typeof body.email === "string" ? serverTrim(body.email) : "";
      const emailError = serverEmailProblem(email);
      if (emailError !== undefined) errors["email"] = emailError;
      const name = typeof body.displayName === "string" ? serverTrim(body.displayName) : "";
      const nameError = nameProblem(name);
      if (nameError !== undefined) errors["displayName"] = nameError;
      const administrator = body.administrator === true;
      const stores = assignments(body.assignments, administrator, errors);
      if (Object.keys(errors).length > 0) return invalid(errors);
      const taken = ctx.people.people().find((p) => same(p.email, email));
      if (taken !== undefined) {
        return problemResponse(409, "person-address-in-use", "Someone in your dealership already has this address.", {
          personId: taken.id,
        });
      }
      const refused = takeRefusal() ?? hit();
      if (refused !== undefined) return refused;
      const person: PersonFixture = {
        id: fakePersonId(0x100 + ctx.people.people().length),
        displayName: name,
        email,
        state: "Invited",
        isAdministrator: administrator,
        invitationExpiresAt: new Date(nowMs() + invitationLifeMs).toISOString(),
        invitationWithdrawn: false,
        stores,
      };
      ctx.people.setPeople([...ctx.people.people(), person]);
      record(person, "People:Invited", { after: auditStores(stores), administrator });
      return HttpResponse.json({ person: view(person), invitationSent: sendEmail() }, { status: 201 });
    }),

    write("put", "/api/admin/people/:id", async (request, id) => {
      const body = (await request.json()) as { displayName?: unknown; administrator?: unknown; assignments?: unknown };
      const errors: Record<string, string> = {};
      const name = typeof body.displayName === "string" ? serverTrim(body.displayName) : "";
      const nameError = nameProblem(name);
      if (nameError !== undefined) errors["displayName"] = nameError;
      const administrator = body.administrator === true;
      const stores = assignments(body.assignments, administrator, errors);
      if (Object.keys(errors).length > 0) return invalid(errors);
      const refused = takeRefusal();
      if (refused !== undefined) return refused;
      const person = find(id);
      if (person === undefined) return notFound();
      if (same(person.id, ctx.people.youId) && person.isAdministrator && !administrator) {
        return cannotChangeYourself("You cannot switch off your own Administrator. Another administrator must do it.");
      }
      // As the server: roles it does not offer (custom roles) are left as they are; only the offered ones are replaced.
      const kept = (rooftopId: string) =>
        (person.stores.find((st) => same(st.rooftopId, rooftopId))?.roleIds ?? []).filter((id) => !peopleRoles.some((r) => same(r.id, id)));
      const merged = storeOrder()
        .map((r) => ({
          rooftopId: r.rooftopId,
          roleIds: [...(stores.find((st) => same(st.rooftopId, r.rooftopId))?.roleIds ?? []), ...kept(r.rooftopId)],
        }))
        .filter((st) => st.roleIds.length > 0);
      const changed: PersonFixture = { ...person, displayName: name, isAdministrator: administrator, stores: merged };
      const others = ctx.people.people().filter((p) => p !== person);
      if (![...others, changed].some((p) => p.state === "Active" && p.isAdministrator)) return lastAdministrator();
      ctx.people.updatePerson(person.id, { displayName: name, isAdministrator: administrator, stores: merged });
      if (person.displayName !== name) record(changed, "People:NameChanged");
      if (!sameStores(person.stores, stores))
        record(changed, "People:RolesChanged", { before: auditStores(person.stores), after: auditStores(stores) });
      if (person.isAdministrator !== administrator)
        record(changed, administrator ? "People:MadeAdministrator" : "People:NoLongerAdministrator");
      return HttpResponse.json(view(changed));
    }),

    write("post", "/api/admin/people/:id/invitation", (_request, id) => {
      const refused = takeRefusal();
      if (refused !== undefined) return refused;
      const person = find(id);
      if (person === undefined) return notFound();
      if (joined(person)) {
        return problemResponse(409, "person-not-invitable", "This person already joined.", {
          detail: "An invitation is only sent to a person who has not joined yet.",
        });
      }
      const limited = hit();
      if (limited !== undefined) return limited;
      const again = person.state === "Deactivated";
      ctx.people.updatePerson(person.id, {
        state: "Invited",
        invitationWithdrawn: false,
        invitationExpiresAt: new Date(nowMs() + invitationLifeMs).toISOString(),
      });
      record(person, again ? "People:InvitedAgain" : "People:InvitationSent");
      return sendEmail()
        ? new HttpResponse(null, { status: 204 })
        : problemResponse(502, "invite-email-failed", "The invitation email could not be sent.", {
            detail: "The invitation was created; send it again later.",
          });
    }),

    write("post", "/api/admin/people/:id/deactivate", (_request, id) => {
      const refused = takeRefusal();
      if (refused !== undefined) return refused;
      const person = find(id);
      if (person === undefined) return notFound();
      if (same(person.id, ctx.people.youId))
        return cannotChangeYourself("You cannot deactivate yourself. Another administrator must do it.");
      if (person.state === "Deactivated") return new HttpResponse(null, { status: 204 });
      if (person.state === "Active" && person.isAdministrator && activeAdministrators() === 1) return lastAdministrator();
      const withdrawing = person.state === "Invited";
      ctx.people.updatePerson(person.id, {
        state: "Deactivated",
        ...(withdrawing ? { invitationWithdrawn: true, invitationExpiresAt: null } : {}),
      });
      record(person, withdrawing ? "People:InvitationWithdrawn" : "People:Deactivated");
      return new HttpResponse(null, { status: 204 });
    }),

    write("post", "/api/admin/people/:id/reactivate", (_request, id) => {
      const refused = takeRefusal();
      if (refused !== undefined) return refused;
      const person = find(id);
      if (person === undefined) return notFound();
      if (person.state === "Active") return new HttpResponse(null, { status: 204 });
      if (!joined(person)) {
        return problemResponse(409, "person-not-joined", "This person never joined.", {
          detail: "Only a person who accepted their invitation can be reactivated. Invite them again instead.",
        });
      }
      ctx.people.updatePerson(person.id, { state: "Active" });
      record(person, "People:Reactivated");
      return new HttpResponse(null, { status: 204 });
    }),

    // `adminResetPersonTwoFactor`: under the lock (and the caller re-check), the person, yourself, not joined (a joined Deactivated person
    // can be reset, as on the server), then the limit; the notice is sent after the change and only says whether it went.
    write("post", "/api/admin/people/:id/two-factor-reset", (_request, id) => {
      const refused = takeRefusal();
      if (refused !== undefined) return refused;
      const person = find(id);
      if (person === undefined) return notFound();
      if (same(person.id, ctx.people.youId))
        return cannotChangeYourself("You cannot reset your own two-factor. Another administrator or DealerDynamo support can do it.");
      if (!joined(person)) {
        return problemResponse(409, "person-not-joined", "This person has not joined.", {
          detail: "Only a person who accepted their invitation and signs in has two-factor to reset.",
        });
      }
      const limited = resetHit();
      if (limited !== undefined) return limited;
      resets.push(person.id);
      record(person, "People:TwoFactorReset");
      const noticeSent = !failNotice;
      failNotice = false;
      return HttpResponse.json({ noticeSent });
    }),
  ];

  return {
    handlers,
    controls: {
      failNextInvitationEmail: () => {
        failEmail = true;
      },
      refuseNextPeopleWrite: (status, slug, title = "The request was refused.") => {
        refusal = { status, slug, title };
      },
      spendInvitationEmails: (count) => {
        if (window === undefined || nowMs() >= window.start + windowMs) window = { start: nowMs(), count: 0 };
        window.count += count;
      },
      failNextSecurityNotice: () => {
        failNotice = true;
      },
      spendTwoFactorResets: (count) => {
        if (resetWindow === undefined || nowMs() >= resetWindow.start + windowMs) resetWindow = { start: nowMs(), count: 0 };
        resetWindow.count += count;
      },
      twoFactorResets: () => [...resets],
    },
  };
}
