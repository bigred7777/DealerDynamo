# Account recovery: appointing an administrator, and two-factor reset: design

13 Dec 2026. Status: written on the owner's instruction "do all three ... go with your picks"; every numbered call is the author's and
can be overruled. The third item (encrypting people's names and addresses) has its own design:
`2026-12-13-people-data-encryption-design.md`.

## 1. Intent

Two gaps were recorded when user management shipped. Both leave a dealership stuck until an engineer changes the database:

- A dealership whose only Active administrator is gone has nobody who can open People, and DealerDynamo staff have no tool to
  appoint one.
- A person who loses their phone and their recovery codes cannot sign in, and nobody can reset their two-factor.

This round closes both with ordinary, audited tools.

## 2. What exists today

- People writes are for dealership administrators only (`/api/admin/people`), serialised by one dealership-wide lock, with the
  caller re-checked inside it. The staff console (`/ops`) can only send an invitation again.
- "Administrator" means Group Admin at every store.
- Sign-in: password, then an authenticator code or a recovery code. An account with no authenticator is taken through enrollment
  at its next sign-in (`loginResponse.mfaEnrollmentRequired`, `getAuthenticator`, `verifyAuthenticator`), then shown ten recovery
  codes. So "reset" needs no new enrollment screens.
- Changing an account's security stamp signs it out everywhere within the existing revalidation window.
- The account email kind `SecurityNotice` has wording but nothing sends it. Account emails are sent through the production
  sender added in user management.
- Staff actions that change a dealer take a required reason (1 to 500 characters) kept in the audit row, and show in the dealer's
  History as done by "DealerDynamo staff".

## 3. Goals, non-goals, anti-goals

Goals: staff can make an existing Active person an administrator; staff can invite a new administrator by name and address; an
administrator can reset a colleague's two-factor; staff can reset any dealership user's two-factor; every one of these is audited,
shown in the dealer's History, and the affected person is told by email.

Non-goals: staff editing roles, deactivating people or otherwise managing a dealer's people; self-service two-factor reset; resetting
a password for someone (forgot-password already exists); two-factor reset for DealerDynamo staff accounts; SMS or email codes as a
second factor.

Anti-goals: a reset that lets anyone in without the person's password; a reset the person never hears about; staff quietly becoming
able to do everything an administrator can; any of this working while staff "view as" the dealer.

## 4. Approaches considered

1. **Narrow, audited staff tools plus an administrator-level reset (chosen).** Staff get exactly two people operations beyond
   re-sending an invitation. Administrators get the reset for colleagues, because a lost phone is routine and should not need a
   support call.
2. Let staff use the dealer's People screens under "view as" with writes enabled. Rejected: it breaks the rule that nothing is
   writable under view-as and would give staff every People write.
3. Self-service two-factor reset by emailed link. Rejected for now: it reduces two-factor to "has the mailbox", which is the same
   factor password reset already uses.

## 5. Calls

- **R1. Appoint an existing person.** On the staff console's dealer page, staff see the dealership's Active people who are not
  administrators (name only, as with pending administrators) and can "Make administrator" with a required reason. It assigns Group
  Admin at every store, exactly as the dealer's own Administrator checkbox does.
- **R2. Invite a new administrator.** Staff can invite a person as an administrator by name and address, with a required reason,
  through the same rules as the dealer's invite (address rules, in-use refusal, 7-day link). The staff console already takes a
  first administrator's name and address at dealer creation, so this exposes nothing new. Staff invitations do not count toward
  the dealership's hourly invitation limit (as today's staff re-send does not).
- **R3. No narrower trigger.** These two are available whenever the dealer is not Closed, not only when no administrator is
  Active: an administrator who exists but cannot sign in looks the same to the system. The reason and the History entry are the
  control.
- **R4. Reset by an administrator.** On a person's page, for an Active person who is not yourself: "Reset two-factor", with a
  confirmation that says what happens. Not offered for Invited or Deactivated people or for yourself.
- **R5. Reset by staff.** On the staff console's dealer page, staff can reset two-factor for any person of that dealership who
  has joined, with a required reason. This is the route for an administrator with no colleague administrator.
- **R6. What a reset does.** Removes the authenticator and all recovery codes, turns two-factor off on the account, and changes
  the security stamp so every session ends. The password is untouched. At the next sign-in the person enters their password and is
  taken through authenticator setup and new recovery codes, as a new person is.
- **R7. The person is told.** A `SecurityNotice` email goes to the person for a reset, and to the person made administrator
  (R1). It says what changed and to contact their administrator or DealerDynamo if they did not expect it. It names no staff member.
  If the email cannot be sent the change still stands and the caller is told the email was not sent.
- **R8. History and audit.** New History entries: "made {person} an administrator" and "invited {person} as an administrator" by
  "DealerDynamo staff" (existing sentences, staff actor), and "reset {person}'s two-factor" by the administrator's name or
  "DealerDynamo staff". Staff audit rows keep the reason and the operator; the dealer's History never shows either.
- **R9. Guards.** All of it runs under the dealership's People lock. A reset is refused for a person who has not joined
  (`person-not-joined`) and for a caller resetting themselves (`cannot-change-yourself`). Dealer-side reset re-checks the caller as
  an Active administrator inside the lock, as every People write does. Nothing here is reachable under view-as.
- **R10. Limits.** At most 10 two-factor resets per dealership per hour (dealer side and staff side counted together), answered
  429 with Retry-After, counted inside the lock after every refusal.
- **R11. Guides and gaps.** The guides drop the two "known gaps" and describe the tools. The dealer guide keeps the advice to have
  two administrators.
- **R12. Mockups.** Every new screen and state goes on the design canvas and the website's Screens page.

## 6. Server

Dealer side (`/api/admin/people`):
- `POST /{id}/two-factor-reset` [adminResetPersonTwoFactor] -> 200 `{ noticeSent }`. 404 unknown id; 409 `person-not-joined`,
  `cannot-change-yourself`; 403 caller no longer an administrator; 429; 503 busy.

Staff side (`/ops/tenants/{tenantId}`), each with body `{ reason }` plus its own fields:
- `GET .../people` [listTenantPeople] -> the dealership's people for these tools only: `{ userId, displayName, state,
  isAdministrator, joined }`. No address, no roles.
- `POST .../people/{userId}/administrator` [makeTenantAdministrator] -> 200 `{ noticeSent }`. 409 `person-not-active`.
- `POST .../administrators` [inviteTenantAdministrator] body `{ email, displayName, reason }` -> 201 `{ userId, invitationSent }`.
  409 `person-address-in-use`; validation as the dealer's invite.
- `POST .../people/{userId}/two-factor-reset` [resetTenantPersonTwoFactor] -> 200 `{ noticeSent }`. 409 `person-not-joined`.
- All refuse a Closed dealer (409 `tenant-closed`).

The existing `pendingAdministrators` field stays; the new list supersedes it for the web but removing it is not part of this round.

The account side of a reset (authenticator, recovery codes, two-factor flag, security stamp) is one operation in the identity
store, run after the People lock is taken and the checks pass. No secret, code or key is returned, logged or audited.

## 7. Web

- Person page (dealer): "Reset two-factor" among an Active colleague's actions; confirm dialog; result notice (with the
  "email could not be sent" variant).
- Staff dealer page: the "Administrator invitations" section grows into "People and access": pending administrators with "Send
  invitation again" (as now); "Invite an administrator"; a short list of people with "Make administrator" (Active
  non-administrators) and "Reset two-factor" (anyone who has joined). Each action asks for the reason in a dialog. Hidden for Closed.
- History sentences for R8.
- Sign-in after a reset is the existing enrollment flow; no new screen.

## 8. Left to the builder

How the identity-side reset is reached from the API given the application login cannot read a person's account link (a narrow
routine, not a broad grant); lock and transaction details; component structure; test names. Existing conventions bind.

## 9. Known limits after this round

A reset still depends on the person knowing their password (by design). Staff accounts have no reset tool. There is no
self-service reset. An administrator with no colleague administrator must contact DealerDynamo.
