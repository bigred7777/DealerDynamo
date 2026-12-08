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

## Stack

ASP.NET Core on .NET 10, SQL Server, RabbitMQ and Redis. One multi-tenant database with row-level security for tenant isolation.

## Documentation

- [Platform design](docs/superpowers/specs/2026-12-05-dealer-platform-design.md)
- [Implementation plans](docs/superpowers/plans/)
- [Operations guides](docs/operations/)
- [Database scripts](src/DealerPlatform.Data/Sql/README.md)

## Licensing

Dealer Dynamo is open source under the [GNU Affero General Public License v3.0](LICENSE).

Commercial licenses, which remove the AGPL's source-sharing obligations, and full acquisition of the source code are also available. See [COMMERCIAL.md](COMMERCIAL.md) or contact <jeffrey.grizzle@dealerdynamo.com>.
