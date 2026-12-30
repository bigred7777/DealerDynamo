<p align="center">
  <img src="docs/images/dealer-dynamo-banner.png" alt="Dealer Dynamo: See You in the Winners Circle!" width="860">
</p>

# Dealer Dynamo

Enterprise automotive dealership platform: **CRM**, **Dealer Websites** and a **Dealer Management System (DMS)** on one shared data foundation.

A lead from the website becomes a CRM opportunity, a desked deal, a sold unit with its accounting postings, and then a service customer, without re-keying anything.

## Status

Dealer Dynamo is under active development and is not yet ready for production use.

| Product | Database model | Business logic and API | User interface |
|---|---|---|---|
| CRM | Done | Done | Daily work and showroom screens built; manager set-up and marketing screens not started |
| Dealer Websites | Done | Not started | Not started |
| DMS | Done | Not started | Not started |

The CRM sends texts through Twilio and email through SendGrid. Each dealer group gets its own provider accounts, set up by staff through an onboarding process, with credentials stored encrypted. This has been tested against stand-ins for both providers and still needs checking against the live services before the first dealer goes live; the [CRM operations guide](docs/operations/crm-intake.md) lists those checks.

The server side of the admin console is built: account statuses that really switch a dealer off, time-limited and audited "view as dealer" sessions, bring-your-own Twilio and SendGrid accounts with verified keys, the dealer administration API and the staff dealer list. See the [staff guide to dealer accounts](docs/operations/admin-console.md).

The staff console (December 2026 plan) is built: sign-in with two-factor, the dealer list, creating a dealer, status changes, contract limits, settings and approved lead sources, and the texting and email onboarding wizards for managed and bring-your-own accounts. It has unit and accessibility tests for every page and a small end-to-end suite against the local stack; it has not yet been used with real Twilio or SendGrid accounts. See the [staff console guide](docs/operations/staff-console.md).

The dealer administration area (December 2026 plan) is built: a dealership's administrators sign in with two-factor and see their onboarding progress, contract limits and approved lead sources, usage, history and messaging providers, change their messaging settings and enter the keys of their own Twilio or SendGrid account. Staff can open the same area as the dealer ("View as dealer admin"), for a limited time, with a reason, behind a banner, and can change only the dealer's settings there. It has unit and accessibility tests for every page and end-to-end tests against the local stack; it has not yet been used with real Twilio or SendGrid accounts. See the [dealer administration guide](docs/operations/dealer-admin.md) and, for staff, "Viewing as a dealer" in the [staff console guide](docs/operations/staff-console.md).

Chat (December 2026 plan) is built: each dealership has one support conversation with DealerDynamo, live in both directions, where staff appear only as "DealerDynamo support"; staff answer from "Dealer chat", an inbox of dealerships ordered by who has waited longest. The users of a dealership can also chat one to one and see each other as Online, Away or Offline, once their administrators have added them on the People page. It has unit, API, realtime and accessibility tests and end-to-end tests in two browsers against the local stack, of the support conversation and of a conversation between two colleagues. See the [dealer chat guide](docs/operations/chat.md) for staff, "Chat" in the [dealer administration guide](docs/operations/dealer-admin.md), and section 9 of the [staff guide to dealer accounts](docs/operations/admin-console.md).

User management (December 2026 plan) is built: on a "People" page in their administration area, a dealership's administrators invite people by email (7-day link, up to 20 invitation emails an hour), give each one the ready-made roles they need at each store or make them an administrator, change names and roles, send an invitation again or withdraw it, and deactivate or reactivate people. Staff can send an administrator's invitation again from the dealer's page in the staff console. The dealership always keeps an active administrator, and nobody can deactivate themselves or remove their own administrator rights. A deactivated person's requests are refused at once in practice, within a minute at most (an open chat page shows that by itself within about a minute while its tab is visible, otherwise when they return to it; an administration page at their next action). Every change appears in the dealer's History; staff viewing as the dealer see People read only. Outside Development, invitations and password resets are sent through the platform's own SendGrid account, which has only been tested against a stand-in so far. It has API, unit and accessibility tests and end-to-end tests against the local stack (invite, accept, chat between the two, deactivate). See "People" in the [dealer administration guide](docs/operations/dealer-admin.md) and section 4.1 of the [staff guide to dealer accounts](docs/operations/admin-console.md).

Account recovery (December 2026 plan) is built: a dealership's administrator can reset a colleague's two-factor sign-in from the colleague's page (their authenticator and recovery codes stop working, they are signed out within a minute, and at their next sign-in they enter their password and set up a new authenticator; the password is unchanged). On a dealer's page in the staff console, "People and access" lists the dealer's people by name and lets staff invite a new administrator, make an active person an administrator, reset the two-factor of anyone who has joined, and send an administrator's invitation again, so a dealership whose only administrator is gone or locked out can be helped without a database change. Inviting, making an administrator and resetting two-factor each need a reason, kept in DealerDynamo's own records with the staff account that acted; sending an invitation again asks for none. A new administrator gets an invitation email with a 7-day link; a person made an administrator, and a person whose two-factor is reset, gets a security notice with no link. The dealer's History shows staff changes as "DealerDynamo staff", never the reason or the staff member, and two-factor resets are limited to 10 an hour per dealership. None of it works while staff view as the dealer. It has API, unit and accessibility tests and end-to-end tests against the local stack. See "People" in the [dealer administration guide](docs/operations/dealer-admin.md), "People and access" in the [staff console guide](docs/operations/staff-console.md) and section 4.1 of the [staff guide to dealer accounts](docs/operations/admin-console.md).

People data encryption (December 2026 plan) is built: the names and email addresses of a dealership's people are stored only encrypted, under that dealership's own key, with a keyed fingerprint of the address so the database still refuses two people with one address; pending invitations and the change log hold no plain copy, and no log line carries any part of an address. Every screen behaves as before. Existing databases are converted by the migrator in four re-runnable steps, the last of which removes the plain columns for good, needs the key-encryption key and is applied only when the operator passes `--remove-plain-people`. It has migration, API and unit tests and an end-to-end test that searches the whole local database for a test person's name and address after real use and finds none. It has not yet run against Azure SQL Database or a live Key Vault. See the [people data encryption runbook](docs/operations/people-data-encryption.md).

CRM daily work (December 2026 plan) is built: a salesperson or BDC agent who signs in lands on My day (new leads waiting for them, customers waiting for their reply, tasks due today, today's appointments) and works a lead from arrival to a booked appointment without leaving DealerDynamo: leads with filters and entry by hand, a lead page with its status, closing, opportunity stage and assignment, customers with search, details and consent, one history of calls, notes, visits, texts and emails, writing to the customer by text or email with every refusal (no agreement, opted out, quiet hours, bounced address, no sender for the store) explained in plain words, tasks, appointments with overlap checks, and the store dashboard for managers. Lists refresh themselves and toasts appear when a lead is assigned to someone or a customer replies. Two server behaviours changed: a lead entered by hand that routing gives to nobody goes to the person who entered it, and the push for a customer's reply goes to the person whose reply it is. It has server, unit and accessibility tests for every page state and an end-to-end journey against the local stack in Chromium; no message in it reaches Twilio or SendGrid (or a stand-in), and it has not yet run against Azure SQL Database or a live Key Vault. See the [CRM guide for salespeople and managers](docs/operations/crm-daily-work.md) and "As built" in the [CRM daily work design](docs/superpowers/specs/2026-12-18-crm-daily-work-design.md).

CRM showroom (December 2026 plan) is built: one Showroom page shows a store's up queue (who takes the next customer who walks in), who is in the showroom now and with whom, and the visits that began on a chosen day and have ended. A greeter or salesperson logs a walk-in for an existing or new customer, for the person who is next up or a named one; that person is told at once with "You're up" on whatever CRM page they have open. Anyone who works leads at the store can end a visit with its outcome, salespeople keep their own place in the queue, and managers move people or remove them. A visit can also be logged from a customer's or a lead's page. A customer has at most one open visit from today at a store: a second walk-in is stopped, and the page offers to tell their salesperson, to hand the visit to the next person up or to take it. A customer who comes back on a later day is always logged again, and a walk-in sent twice after a lost answer is one visit. Only somebody typed in as new whose email or phone does not match can still be logged twice. It has server, unit and accessibility tests and an end-to-end journey in several browser windows against the local stack in Chromium; it has not yet run against Azure SQL Database. See the [showroom guide](docs/operations/crm-showroom.md) and "As built" in the [CRM showroom design](docs/superpowers/specs/2026-12-23-crm-showroom-design.md) and in the [return visits design](docs/superpowers/specs/2026-12-25-crm-return-visits-design.md).

## Stack

ASP.NET Core on .NET 10, SQL Server, RabbitMQ and Redis. One multi-tenant database with row-level security for tenant isolation. Twilio for SMS and SendGrid for email, with Azure DNS for per-dealer sending domains and Azure Key Vault for encryption keys.

## Run it locally

You need the .NET 10 SDK, Docker, Node.js 22 or later and the Aspire CLI 17.0.1 or a later 17.x release. Check the CLI's version with:

```sh
aspire --version
```

If you don't have it, install it as a .NET global tool with `dotnet tool install -g Aspire.Cli`, or use one of the other ways on the Aspire site's install page. If it is older than 17.0.1, update it the same way you installed it: `dotnet tool update -g Aspire.Cli` for the .NET tool, or `aspire update --self` if you used the install script (an npm or Nix install prints the update steps instead). Then, from the repository root:

```sh
aspire run
```

`aspire.config.json` in the repository root tells the CLI which project is the AppHost. From another folder, use `aspire run --apphost src/DealerPlatform.AppHost`. `dotnet run --project src/DealerPlatform.AppHost` still works too: it hands over to the Aspire CLI, and if the CLI isn't on your `PATH` the build fetches the matching version from NuGet with `dnx`. Stop the host with Ctrl+C, or with `aspire stop` from another terminal.

The Aspire AppHost starts SQL Server (its data kept in a Docker volume), RabbitMQ and Redis in containers, using the same image tags as the tests, then runs the migrator, which applies the migrations, loads the demo data and, on the first run, creates a platform operator account, `operator@example.com`. After that it builds and starts the API and the Workers in the Development environment. Once the API is running it starts `web`, the staff console's Vite dev server (`src/DealerPlatform.Web`, after an `npm install`), which proxies the API's paths to the API; open its HTTPS address from the dashboard. Its certificate is a self-signed development certificate, so the browser warns the first time. The web app's own commands are in [its README](src/DealerPlatform.Web/README.md). Each runtime role connects through its own SQL login. The console prints the dashboard's login link, where you can follow each resource's state, logs and traces. `aspire describe` lists the resources and their states from another terminal.

Every password and key (the SQL logins, the operator's password, the local encryption key) is generated on the first run and kept on this machine in the AppHost's Aspire secrets file. Nothing secret is in the repository. To read the operator's password, from the repository root:

```sh
aspire secret get Parameters:operator-password
```

`aspire secret list` shows every entry and `aspire secret path` shows where the file is (under `.aspire/secrets` in your home folder, one file per environment; the local host uses `Development`). Keep those secrets and the SQL volume together: the encryption key protects data in the database, so if you delete one, delete the other too (`docker volume ls` shows the volume, named after the AppHost).

If the API stops at startup with a missing `src/DealerPlatform.Api/wwwroot/` folder (after a web build's `wwwroot` was deleted), rebuild it once with `dotnet build src/DealerPlatform.Api --no-incremental`.

In local development no email is sent. The API writes each account email (invitations, password resets, security notices) as a JSON file to `src/DealerPlatform.Web/playwright/.mail/` (git-ignored; the AppHost sets `Account:DevelopmentMailFolder`, which the API refuses outside Development). To accept an invitation by hand, open the file's `link` with the web app's own address in place of `https://localhost`. The end-to-end tests read the same folder. Outside Development the API sends account emails through the platform's own SendGrid account and refuses to start without it: set `Account:Email:Provider` (`SendGrid`), `Account:Email:FromAddress` and the secret `Account:Email:ApiKey` (a Mail Send key, from Key Vault or the environment, never a file in the repository). The settings are listed in the [CRM operations guide](docs/operations/crm-intake.md).

### The staff console

The `web` resource is the staff console. Its address is assigned by Aspire on each run: open it from the dashboard (the `web` row's HTTPS link, `https://localhost:` and a port number), or read it with `aspire describe`. The browser warns about the self-signed certificate the first time.

Sign in as the development operator: `operator@example.com`, with the password from `aspire secret get Parameters:operator-password`. Staff always use two-factor sign-in, so the first sign-in asks you to set up an authenticator app (scan the QR code or type the key) and shows recovery codes once. What each screen does is in the [staff console guide](docs/operations/staff-console.md).

The web app's unit, accessibility and type tests need no running stack. From `src/DealerPlatform.Web`:

```sh
npm install
npm run lint
npm run typecheck
npm test
```

(One command per line, so it works the same in Windows PowerShell 5.1, which has no `&&`.)

The end-to-end suite (Playwright, Chromium) runs against the stack `aspire run` started, and creates test dealers named "E2E test" with a run id in it. Install the browser once with `npx playwright install chromium`, then, with the host running, from `src/DealerPlatform.Web`:

```sh
export DP_E2E_BASE_URL=https://localhost:<the web port>
export DP_E2E_OPERATOR_PASSWORD="$(aspire secret get Parameters:operator-password)"
export DP_E2E_WEBHOOK_SIGNING_KEY="$(aspire secret get Parameters:webhook-signing-key)"
npm run e2e
```

In PowerShell: `$env:DP_E2E_BASE_URL="https://localhost:<the web port>"`, `$env:DP_E2E_OPERATOR_PASSWORD = aspire secret get Parameters:operator-password`, `$env:DP_E2E_WEBHOOK_SIGNING_KEY = aspire secret get Parameters:webhook-signing-key`, then `npm run e2e`. The webhook signing key is one the AppHost generates on its first run and gives the API; `e2e/crm-daily-work.spec.ts` uses it to post a made-up inbound text to the local API, and stops with the reason when it is not set. If the operator has no authenticator yet, the suite sets one up and keeps its key in `src/DealerPlatform.Web/playwright/.auth/` (git-ignored, on this machine only). If you already set one up by hand, also set `DP_E2E_OPERATOR_TOTP_SECRET` to the key the setup page showed. The suite runs only against this machine: `DP_E2E_BASE_URL` and `DP_E2E_PRODUCTION_URL` must name `localhost`, `127.0.0.1` or `::1`, or it stops before running anything. **Warning:** it creates dealers that cannot be deleted, so set `DP_E2E_ALLOW_REMOTE=1` to run it against another host only when that host is a disposable test stack. To check the production build under the API's Content-Security-Policy: `npm run build`, restart the `api` resource (`aspire resource api restart`) so it serves the new build, then `npm run e2e:build` with `DP_E2E_PRODUCTION_URL` set to the API's HTTPS address (`https://localhost:52133` by default) and `DP_E2E_OPERATOR_PASSWORD` set as above. That project signs in at the API's address itself, so it does not need `DP_E2E_BASE_URL`. The server tests check the same build without a browser (`WebBuildTests` in the Platform suite: no inline script or style, every referenced file served). They are skipped when there is no build; set `DP_REQUIRE_WEB_BUILD=1` to make a missing build fail instead, for example right after `npm run build` in a gate. They check `src/DealerPlatform.Api/wwwroot` unless `DP_WEB_BUILD_DIR` names another build folder (one with `index.html` in it). Delete `src/DealerPlatform.Api/wwwroot` afterwards if you do not want the API to keep serving that build.

Two specs reach the database directly: `e2e/account-recovery.spec.ts` sets up a state the product never allows (a dealership whose only administrator is deactivated), and `e2e/people-encryption.spec.ts` searches the whole database, read only, for the test people's names and addresses, which must be stored only encrypted. Both run `sqlcmd` inside the AppHost's SQL Server container with `docker exec`, using the password the container already holds, so the `docker` command must reach the containers `aspire run` started. It finds the container by itself (the `sql-...` container with the AppHost's `sql-data` volume); set `DP_E2E_SQL_CONTAINER` to its name if it cannot (`export DP_E2E_SQL_CONTAINER=<name>`, or in PowerShell `$env:DP_E2E_SQL_CONTAINER="<name>"`; `docker ps` lists the names). Each spec checks this before it creates anything and stops with the reason if `docker` cannot be run or the container is not found. They need the local stack: with `DP_E2E_ALLOW_REMOTE=1` they stop at once, because the container they reach is this machine's, not the remote host's. With Podman and no `docker` command, put a command named `docker` that runs Podman on your PATH (for example the `podman-docker` package, or a script that runs `podman "$@"`): the suite starts `docker` itself, so a shell alias is not enough.

A full `npm run e2e` takes about 10 minutes on a development machine, about 3 of them in `e2e/account-recovery.spec.ts` and 1 each in `e2e/crm-daily-work.spec.ts` and `e2e/crm-showroom.spec.ts`; `npm run e2e -- e2e/account-recovery.spec.ts` runs that spec on its own (after the sign-in setup).

Playwright keeps a trace of a failed run under `src/DealerPlatform.Web/test-results/` (git-ignored). A trace records what was typed and shown, including the operator's password and the authenticator set-up link: never upload it anywhere, for example as a CI artifact, and delete it when you are done. When the `CI` variable is set, no trace is kept at all, since the HTML report made there would embed it.

### Upgrading a local database to encrypted people

People data encryption stores dealership people's names and addresses only encrypted ([runbook](docs/operations/people-data-encryption.md)). On a local database from before it, the first `aspire run` of a build that contains it converts every person, makes the encrypted columns required and holds back the last step, saying so in the migrator's log ("People data encryption step (d) ... and any later migration were not applied: --remove-plain-people was given, but ..."); it still exits 0 and records that a run completed, but the API and the Workers of this build refuse to start, because the migrations held back are missing (their log names them). Stop the host and run `aspire run` once more. The AppHost always passes `--remove-plain-people` (local development only; a production deploy passes it once, by the operator's choice), so that second `aspire run` removes the plain name and address columns for good, applies every later migration, and the API and Workers start. From then on a build from before people data encryption cannot run on that SQL volume (the API and Workers of a build from the switch onwards refuse to start on a database that is not converted, and older builds read columns that are gone): keep a separate volume if you need to go back to an older branch. As before, the Aspire secrets file and the SQL volume belong together: the local key in it is what the people's encryption keys are wrapped with.

### Upgrading from the Aspire 13 host

The host moved from Aspire 13.6.5 to Aspire 17.0.1 in December 2026. What changed for you:

- You start it with `aspire run` and need the Aspire CLI 17.0.1 or later (see above). The AppHost is now an ordinary .NET project; Aspire's dashboard and orchestrator come from the CLI rather than from NuGet packages.
- The API, the Workers and the migrator are added to the AppHost by path, and Aspire builds each of them before it starts them.
- RabbitMQ and Redis now use the same image tags as the tests, so the first run pulls them: RabbitMQ is pinned to `rabbitmq:4.4.1-management-alpine`, and Redis uses the floating `7-alpine` tag, as `tests/DealerPlatform.Testing/RedisFixture.cs` does.
- Generated secrets moved from the .NET user-secrets store (`dotnet user-secrets list --project src/DealerPlatform.AppHost`) to the Aspire secrets file. You don't need to do anything: on its first run the new host copies the stored values across, so the SQL volume and the demo data keep working. The old user-secrets file is left as it was. If you ever start from scratch, delete the SQL volume and both secrets files, because the secrets and the SQL volume belong together. The new file is the one `aspire secret path` shows. Clear the old store too, with `dotnet user-secrets clear --project src/DealerPlatform.AppHost`; if only the new file is deleted, the CLI copies the old secrets back in on the next run. The old store is `%APPDATA%\Microsoft\UserSecrets\<id>\secrets.json` on Windows and `~/.microsoft/usersecrets/<id>/secrets.json` on Linux and macOS, where `<id>` is the `UserSecretsId` in the AppHost project file.
- No containers, images or deployment settings were added: the host is still for local development only.

#### First run on Windows after upgrading

1. Back up the old user-secrets file (`%APPDATA%\Microsoft\UserSecrets\<id>\secrets.json`, where `<id>` is the `UserSecretsId` in the AppHost project file) to a safe place.
2. Run `aspire --version` and check it shows 17.0.1 or a later 17.x release.
3. From the repository root, run `aspire run`.
4. In a second terminal, run `aspire secret path` to see where the new secrets file is, then `aspire secret list`. It should show the same `Parameters:*` keys as `dotnet user-secrets list --project src/DealerPlatform.AppHost`.
5. Run `aspire describe`. The migrator should show as finished with exit code 0, and `api` and `workers` as running.
6. Open the `web` address from the dashboard and sign in as `operator@example.com` with the password from `aspire secret get Parameters:operator-password`.
7. Run `git status`: `aspire.config.json` should be unchanged.

If the migrator fails right after the upgrade, the secrets were most likely not carried over, so the new host is using passwords and keys that don't match the SQL volume. Stop the host, put the backup back in place, and do not delete the SQL volume: it still holds data that only the old keys can read.

The tests don't use the AppHost. They start their own containers: `dotnet test`. Building the whole solution also builds the AppHost, which sets up the Aspire CLI tooling if it is not already on the `PATH` (it needs network access the first time).

To write the API's OpenAPI document (the console and dealer administration routes), with no database or containers needed:

```sh
dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument
```

The target writes nothing when the API project is already built and unchanged, so touch one of its source files first (for example
`src/DealerPlatform.Api/Program.cs`); the [web app's README](src/DealerPlatform.Web/README.md#regenerating-api-types) shows how, in PowerShell too.
It is written to `src/DealerPlatform.Api/obj/DealerPlatform.Api.json`. In the Development environment the running API also serves it at `/openapi/v1.json`.

## Documentation

- [Platform design](docs/superpowers/specs/2026-12-05-dealer-platform-design.md)
- [SMS and email delivery design](docs/superpowers/specs/2026-12-06-messaging-providers-design.md)
- [Implementation plans](docs/superpowers/plans/)
- [Operations guides](docs/operations/)
- [CRM guide for salespeople and managers](docs/operations/crm-daily-work.md)
- [Showroom guide for greeters, salespeople and managers](docs/operations/crm-showroom.md)
- [Database scripts](src/DealerPlatform.Data/Sql/README.md)

## Licensing

Dealer Dynamo is open source under the [GNU Affero General Public License v3.0](LICENSE).

Commercial licenses, which remove the AGPL's source-sharing obligations, and full acquisition of the source code are also available. See [COMMERCIAL.md](COMMERCIAL.md) or contact <jeffrey.grizzle@dealerdynamo.com>.
