# User management: design

13 Dec 2026. Status: written on the owner's instruction "go with your picks"; every numbered call below is the author's and can be
overruled.

## 1. Intent

A dealership administrator can add people to the dealership, decide what each person can do at each store, and take access away,
without asking DealerDynamo. It also gives colleague chat somebody to talk to, and it is needed before any CRM screen is useful to
more than one person.

## 2. What exists today

- `platform.User` (per dealership; `Invited`, `Active`, `Disabled`; unique address per dealership), linked to one sign-in account by
  `IdentityProviderSubject` once the invitation is accepted. One account belongs to one user of one dealership.
- Invitations: `identity.usp_CreateInvite` (callable by the application login, 7-day single-use token, only the latest works),
  `InviteService.AcceptAsync`, and the web page where the invited person sets a password. Only the staff console sends one today
  (the first administrator, and `resendInvite`).
- Roles: ten per dealership, copied from templates when the dealership is created (Salesperson, BDC Agent, Sales Manager, F&I
  Manager, Service Advisor, Technician, Parts Counter, Office, General Manager, Group Admin). `UserRooftopRole` assigns a role to a
  user at one store. "Administrator" already means: holds `tenant.admin` at every store, which only Group Admin grants.
- A disabled user is refused and signed out (`UserStatusCache`); permissions are cached for up to 60 seconds.
- The dealer administration area (`/admin`, also shown to staff under "view as") and its History page.
- Account emails (invitation, password reset) are written to a folder in development and only logged otherwise: **there is no
  production sender**. See U16.

## 3. Goals, non-goals, anti-goals

Goals: invite a person; see everyone and their state; change a person's name and roles per store; make or unmake an administrator;
deactivate and reactivate; send an invitation again or withdraw it; every change in History; colleague chat works between two real
users, proven end to end.

Non-goals (this round): creating or editing roles and their permissions; store (rooftop) management; teams and departments; seat
limits by plan; changing a person's address; an administrator resetting someone's password or two-factor; managers who are not
administrators managing people (`user.manage` stays unused); bulk import; staff managing a dealer's people from the staff console
beyond the existing invitation re-send.

Anti-goals: a dealership left with no administrator; an administrator locking themselves out by accident; a screen that reveals
whether an address has an account at another dealership; anything writable while staff view as the dealer.

## 4. Approaches considered

1. **Ready-made roles only, administrators only (chosen).** Assign the ten existing roles per store. Smallest build that makes the
   platform multi-user; no new permission model; the dangerous part (who is an administrator) has two simple guards.
2. Role editor included. Lets a dealership tailor roles, but an editor is where over-granting and lock-outs come from, and the
   permissions cannot be explained well until the CRM screens that use them exist. Later project.
3. Delegated management (`user.manage` holders manage their own store). Useful for groups with many stores; needs rules for what a
   manager may grant. Later, once a dealership can have more than one store.

## 5. Calls

- **U1. Who.** Only dealership administrators, in the administration area: a new page "People" at `/admin/people`. All endpoints
  under `/api/admin` (which already requires `tenant.admin` at every store).
- **U2. Roles.** The dealership's existing roles, shown by name with a one-line description. Group Admin is not offered in the
  per-store role list; it is a separate "Administrator" switch on the person, and switching it on assigns Group Admin at every
  store, off removes it everywhere.
- **U3. A person needs at least one thing.** Either Administrator, or at least one role at one store. A person may hold several
  roles at a store.
- **U4. Invite.** Address, name (1 to 100 characters after trimming, the width of the existing column), Administrator switch, roles
  per store. Creates the user as Invited with the assignments, creates
  the invitation and emails the link (7 days). If the email cannot be sent the person is still created and the screen says so, with
  "Send again". At most 20 invitation emails per dealership per hour.
- **U5. Address rules.** Trimmed, compared without regard to case, at most 254 bytes in UTF-8 (what a sign-in account
  holds: a longer address could be invited but never accepted). An address already used by a person of
  this dealership is refused with a link to that person. Nothing is said about other dealerships: if the address already has an
  account elsewhere, the invited person is told so on the acceptance page (existing behaviour) and the administrator sees the
  invitation stay unaccepted. One address, one dealership, for now.
- **U6. Send again and withdraw.** "Send again" makes a new link and voids the old one. "Withdraw invitation" sets the person to
  Disabled and voids the link; they stay listed under "Deactivated" as "Invitation withdrawn". "Invite again" on such a person
  returns them to Invited with a new link.
- **U7. Deactivate and reactivate.** For a person who has accepted. Deactivated people cannot sign in, are signed out within the
  existing cache window, keep their history, and appear read-only in chat as built. Reactivate restores Active with the same roles;
  a person who never joined (Invited, or invitation withdrawn) is not reactivated but invited again.
- **U8. Two guards, enforced on the server under a lock.** (a) The dealership always has at least one Active administrator: the
  last one cannot be deactivated or have Administrator switched off. An Invited administrator does not count. (b) You cannot
  deactivate yourself or switch off your own Administrator; another administrator must.
- **U9. Edit.** Name, Administrator, roles per store. Not the address. Changes apply within 60 seconds for a signed-in person (the
  existing permission cache), stated on the screen.
- **U10. History.** Each change is recorded and shown on the History page in the dealer's words (invited, invitation sent again,
  invitation withdrawn, name changed, roles changed with before and after, made administrator, no longer administrator,
  deactivated, reactivated), with who did it. No address of the acting staff member, as today.
- **U11. View as.** Staff viewing as the dealer see People and a person read-only: no invite, edit, deactivate or send-again
  controls, and the server refuses those writes under impersonation as it does for every write but settings.
- **U12. Staff console.** Unchanged. `resendInvite` keeps working and shares the sending code.
- **U13. Chat.** No change to chat. A newly Active person appears in colleagues; the end-to-end suite gains a colleague
  conversation in both directions and the deactivated-colleague state.
- **U14. Lists.** People are shown in three groups by state (Active, Invited, Deactivated) with counts, sorted by name; the list is
  not paged in this round (a dealership has tens of people, not thousands) and has a filter box by name or address.
- **U15. Mockups.** Every new screen and state is drawn on the design canvas and added to `website/screens.html`.
- **U16. Production email for account messages.** Invitations are useless if nothing sends them. This round adds a production
  `IAccountEmailSender` that sends through the platform's own email provider account, configured by the operator (settings and a
  secret reference, never in the repository), reusing the existing SendGrid client code where it fits. It is tested against a fake
  provider only. If it is not configured outside development, start-up fails with a clear message rather than logging invitations
  nowhere. This also fixes the first administrator's invitation and password resets.

## 6. Server

Endpoints (`/api/admin/people`, operation names in brackets):

- `GET /` [adminListPeople]: every person: id, name, address, state, `isYou`, `isAdministrator`, `invitationExpiresAt` or null,
  `invitationWithdrawn`, and per store the role ids.
- `GET /options` [adminGetPeopleOptions]: the stores (id, name) and the assignable roles (id, name, description), Group Admin left
  out.
- `POST /` [adminInvitePerson]: U4. 201 with the person and `invitationSent`. 409 `person-address-in-use` (with the person's id).
  400 `validation-failed` (field messages in `errors`, as every other endpoint) for a bad address, a bad name, an unknown store or
  role, Group Admin given as a role, a store listed twice, or nothing assigned (U3). 429 over the hourly limit.
- `PUT /{id}` [adminUpdatePerson]: U9. 400 `validation-failed` as above. 409 `last-administrator`, 409 `cannot-change-yourself`.
- `POST /{id}/invitation` [adminSendInvitation]: U6 send again and invite again. 409 `person-not-invitable` when the person has
  accepted. 502 `invite-email-failed` as the staff console does.
- `POST /{id}/deactivate` [adminDeactivatePerson] and `POST /{id}/reactivate` [adminReactivatePerson]: U6 withdraw, U7, U8. 409
  `person-not-joined` to reactivate a person who never joined.

None carries `AllowImpersonatedWrite`. Not-found for an id of another dealership (row-level security already hides it). The
invitation token is never returned, logged or audited. Role descriptions come from one table in code keyed by template code.

The two guards (U8) take a lock that serialises administrator changes for the dealership, then count Active administrators inside
the same transaction as the change. Built (Task 3): every People write takes the dealership's lock and then re-reads the caller from
the database; a caller who is no longer an Active administrator is refused (403) and nothing changes, so nobody acts on cached
permissions. The last-administrator count stays as an invariant after the change; with the re-check it cannot be reached through
the API today.

## 7. Web

- `/admin/people`: the list (U14), "Invite a person". Empty Invited and Deactivated groups are not shown.
- `/admin/people/invite`: the form (U4); on success back to the list with a notice naming the person, or the "email could not be
  sent" notice with "Send again".
- `/admin/people/{id}`: the person: state, name, Administrator, roles per store, and the actions their state allows. Guard refusals
  (U8) are explained before the click where the page already knows (the last administrator's switch is disabled with the reason;
  your own deactivate is absent) and after it when the server refuses.
- With one store, the per-store grid is a single list of roles with no store heading.
- "People" joins the administration menu after Overview. Under view-as the pages are read-only (U11).
- History wording for U10.

## 8. Left to the builder

Table and lock details, the exact shape of the audit rows, component structure, test names. The existing conventions bind: tenant
isolation by row-level security, no secrets in logs or audit, dealer's voice in dealer areas, no em dashes, dates like 13 Dec 2026,
no real waits in unit tests, OpenAPI snapshot regenerated.

## 9. Known limits after this round

One address belongs to one dealership. No role editing. A new store (when stores can be added) will need existing administrators
to be given Group Admin there. An administrator cannot reset a colleague's two-factor. No seat limits.
