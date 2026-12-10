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

You need the .NET 10 SDK, Docker and Node.js 22 or later. From the repository root:

```sh
dotnet run --project src/DealerPlatform.AppHost
```

The .NET Aspire AppHost starts SQL Server (its data kept in a Docker volume), RabbitMQ and Redis in containers, then runs the migrator, which applies the migrations, loads the demo data and, on the first run, creates a platform operator account, `operator@example.com`. After that it starts the API and the Workers in the Development environment. Once the API is running it starts `web`, the staff console's Vite dev server (`src/DealerPlatform.Web`, after an `npm install`), which proxies the API's paths to the API; open its HTTPS address from the dashboard. Its certificate is a self-signed development certificate, so the browser warns the first time. The web app's own commands are in [its README](src/DealerPlatform.Web/README.md). Each runtime role connects through its own SQL login. The console prints the dashboard's login link, where you can follow each resource's state, logs and traces.

Every password and key (the SQL logins, the operator's password, the local encryption key) is generated on the first run and kept in this machine's user secrets for the AppHost. Nothing secret is in the repository. To read the operator's password:

```sh
dotnet user-secrets list --project src/DealerPlatform.AppHost
```

The entry is `Parameters:operator-password`. Keep those secrets and the SQL volume together: the encryption key protects data in the database, so if you delete one, delete the other too (`docker volume ls` shows the volume, named after the AppHost).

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
