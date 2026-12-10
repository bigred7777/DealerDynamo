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
| CRM | Done | Done | Not started |
| Dealer Websites | Done | Not started | Not started |
| DMS | Done | Not started | Not started |

The CRM sends texts through Twilio and email through SendGrid. Each dealer group gets its own provider accounts, set up by staff through an onboarding process, with credentials stored encrypted. This has been tested against stand-ins for both providers and still needs checking against the live services before the first dealer goes live; the [CRM operations guide](docs/operations/crm-intake.md) lists those checks.

The server side of the admin console is built: account statuses that really switch a dealer off, time-limited and audited "view as dealer" sessions, bring-your-own Twilio and SendGrid accounts with verified keys, the dealer administration API and the staff dealer list. The console screens come next. See the [staff guide to dealer accounts](docs/operations/admin-console.md).

## Stack

ASP.NET Core on .NET 10, SQL Server, RabbitMQ and Redis. One multi-tenant database with row-level security for tenant isolation. Twilio for SMS and SendGrid for email, with Azure DNS for per-dealer sending domains and Azure Key Vault for encryption keys.

## Run it locally

You need the .NET 10 SDK, Docker, Node.js 22 or later and the Aspire CLI 17.0.1 or a later 17.x release. Check the CLI's version with:

```sh
aspire --version
```

If it is older than 17.0.1, update it with `aspire update --self` (an npm or Nix install prints the update steps instead). If you don't have it, install it as a .NET global tool with `dotnet tool install -g Aspire.Cli` (update that later with `dotnet tool update -g Aspire.Cli`), or use one of the other ways on the Aspire site's install page. Then, from the repository root:

```sh
aspire run
```

`aspire.config.json` in the repository root tells the CLI which project is the AppHost. From another folder, use `aspire run --apphost src/DealerPlatform.AppHost`. `dotnet run --project src/DealerPlatform.AppHost` still works too: it hands over to the Aspire CLI, and if the CLI isn't on your `PATH` the build fetches the matching version from NuGet with `dnx`. Stop the host with Ctrl+C, or with `aspire stop` from another terminal.

The Aspire AppHost starts SQL Server (its data kept in a Docker volume), RabbitMQ and Redis in containers, using the same image versions as the tests, then runs the migrator, which applies the migrations, loads the demo data and, on the first run, creates a platform operator account, `operator@example.com`. After that it builds and starts the API and the Workers in the Development environment. Once the API is running it starts `web`, the staff console's Vite dev server (`src/DealerPlatform.Web`, after an `npm install`), which proxies the API's paths to the API; open its HTTPS address from the dashboard. Its certificate is a self-signed development certificate, so the browser warns the first time. The web app's own commands are in [its README](src/DealerPlatform.Web/README.md). Each runtime role connects through its own SQL login. The console prints the dashboard's login link, where you can follow each resource's state, logs and traces. `aspire describe` lists the resources and their states from another terminal.

Every password and key (the SQL logins, the operator's password, the local encryption key) is generated on the first run and kept on this machine in the AppHost's Aspire secrets file. Nothing secret is in the repository. To read the operator's password, from the repository root:

```sh
aspire secret get Parameters:operator-password
```

`aspire secret list` shows every entry and `aspire secret path` shows where the file is (under `.aspire/secrets` in your home folder, one file per environment; the local host uses `Development`). Keep those secrets and the SQL volume together: the encryption key protects data in the database, so if you delete one, delete the other too (`docker volume ls` shows the volume, named after the AppHost).

### Upgrading from the Aspire 13 host

The host moved from Aspire 13.6.5 to Aspire 17.0.1 in December 2026. What changed for you:

- You start it with `aspire run` and need the Aspire CLI 17.0.1 or later (see above). The AppHost is now an ordinary .NET project; Aspire's dashboard and orchestrator come from the CLI rather than from NuGet packages.
- The API, the Workers and the migrator are added to the AppHost by path, and Aspire builds each of them before it starts them.
- RabbitMQ and Redis now use the tests' pinned images (`rabbitmq:4.4.1-management-alpine`, `redis:7-alpine`), so the first run pulls them.
- Generated secrets moved from the .NET user-secrets store (`dotnet user-secrets list --project src/DealerPlatform.AppHost`) to the Aspire secrets file. You don't need to do anything: on its first run the new host copies the stored values across, so the SQL volume and the demo data keep working. The old user-secrets file is left as it was. If you ever start from scratch, delete the SQL volume and both secrets files (`aspire secret path` shows the new one; the old one is the user-secrets file for the AppHost).
- No containers, images or deployment settings were added: the host is still for local development only.

The tests don't use the AppHost. They start their own containers: `dotnet test`.

To write the API's OpenAPI document (the console and dealer administration routes), with no database or containers needed:

```sh
dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument
```

It is written to `src/DealerPlatform.Api/obj/DealerPlatform.Api.json`. In the Development environment the running API also serves it at `/openapi/v1.json`.

## Documentation

- [Platform design](docs/superpowers/specs/2026-12-05-dealer-platform-design.md)
- [SMS and email delivery design](docs/superpowers/specs/2026-12-06-messaging-providers-design.md)
- [Implementation plans](docs/superpowers/plans/)
- [Operations guides](docs/operations/)
- [Database scripts](src/DealerPlatform.Data/Sql/README.md)

## Licensing

Dealer Dynamo is open source under the [GNU Affero General Public License v3.0](LICENSE).

Commercial licenses, which remove the AGPL's source-sharing obligations, and full acquisition of the source code are also available. See [COMMERCIAL.md](COMMERCIAL.md) or contact <jeffrey.grizzle@dealerdynamo.com>.
