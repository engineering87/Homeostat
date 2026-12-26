# Platforms

Where Homeostat runs: the .NET version it targets, the operating systems it is tested on, the minimum versions of the
client libraries its integration packages depend on, and Native AOT support per package.

## .NET

| | Supported |
|---|---|
| Target framework | `net10.0` (.NET 10, long-term support) |
| Runs on | .NET 10 and .NET 11: continuous integration runs the unit tests on both |
| SDK to build the repository | .NET 10 SDK, 10.0.100 or a later feature band (`global.json`) |
| Application types | ASP.NET Core, worker services and any application on the generic host (`Microsoft.Extensions.Hosting`) |

An application that targets `net11.0` references the same packages: NuGet uses their `net10.0` build. Native AOT is
checked on .NET 10 only.

.NET 8 and .NET 9 are not targeted: they reached end of support on November 10, 2026. New .NET versions are added as
they are released; see [Versioning](versioning.md#net-support).

## Operating systems

Continuous integration builds, tests and runs the Native AOT smoke test on **Linux** (Ubuntu, x64), and runs the unit
tests on **Windows** (x64) in a culture with a comma as the decimal separator (`it-IT`). Homeostat has no
operating-system-specific code paths beyond what .NET itself abstracts, so **macOS is expected to work**, but it is not
tested in CI: report any problem as an issue.

A few behaviors depend on the platform:

- Signal recording files are created readable and writable only by the application's user on Linux and macOS; on
  Windows the file gets the default permissions of its directory.
- Time zones in configuration (seasonal rules) are resolved with `TimeZoneInfo.FindSystemTimeZoneById`, which accepts
  IANA ids (`Europe/Berlin`) and Windows ids (`W. Europe Standard Time`) on every platform where .NET has ICU time
  zone data; containers built on minimal images may need the `tzdata` package.
- The Kubernetes integration reads the service account files mounted in Linux pods.

## Client libraries

Integration packages reference the client library of their technology. The versions below are the minimum
versions: the ones the packages are built and tested against, taken from
[`Directory.Packages.props`](https://github.com/engineering87/Homeostat/blob/main/Directory.Packages.props). Later versions of the same major version work as usual
with NuGet.

| Package | Depends on | Minimum version |
|---|---|---|
| `Homeostat` | `Microsoft.Extensions.*` (hosting, DI, options, logging, configuration abstractions) | 10.0.15 |
| `Homeostat.HealthChecks` | `Microsoft.Extensions.Diagnostics.HealthChecks` | 10.0.15 |
| `Homeostat.Http`, `Homeostat.Kubernetes`, `Homeostat.Azure`, `Homeostat.Artemis` | `Microsoft.Extensions.Http` | 10.0.15 |
| `Homeostat.AspNetCore` | ASP.NET Core shared framework | .NET 10 |
| `Homeostat.Caching` | `Microsoft.Extensions.Caching.Memory` | 10.0.15 |
| `Homeostat.Polly` | `Polly.Core` | 8.9.1 |
| `Homeostat.Grpc` | `Grpc.Net.ClientFactory` | 2.85.0 |
| `Homeostat.EntityFrameworkCore` | `Microsoft.EntityFrameworkCore.Relational` | 10.0.15 |
| `Homeostat.Redis` | `StackExchange.Redis` | 3.5.0 |
| `Homeostat.MongoDB` | `MongoDB.Driver` | 3.14.1 |
| `Homeostat.ServiceBus` | `Azure.Messaging.ServiceBus` | 7.21.0 |
| `Homeostat.RabbitMQ` | `RabbitMQ.Client` | 7.3.0 |
| `Homeostat.Kafka` | `Confluent.Kafka` | 2.16.0 |
| `Homeostat.FeatureManagement` | `Microsoft.FeatureManagement` | 4.8.0 |
| `Homeostat.OpenFeature` | `OpenFeature` | 2.14.2 |
| `Homeostat.Aspire.Hosting` | `Aspire.Hosting` | 13.6.5 |
| `Homeostat.Testing` | `Microsoft.Extensions.TimeProvider.Testing` | 10.11.1 |
| `Homeostat.Cli` | `System.CommandLine` | 2.0.14 |

`Homeostat.EntityFrameworkCore` references EF Core's relational layer but no database provider: it works with the
relational provider the application already uses (SQL Server, PostgreSQL, MySQL, SQLite, Oracle). It adds its
interceptor with EF Core's `ConfigureDbContext`, which appeared in EF Core 9; the package is built against EF Core 10,
the minimum version above.

Packages without a client library:

- The database support of `Homeostat` references no database provider: bring yours (SqlClient, Npgsql, MySqlConnector,
  Microsoft.Data.Sqlite, Oracle). `AddNpgsqlPoolSignal` reads the metrics of **Npgsql 10 or later**.
- `Homeostat.Artemis` talks to the broker's management API over HTTP; any ActiveMQ Artemis version with Jolokia
  enabled on the web console works.
- `Homeostat.Kubernetes` and `Homeostat.Azure` call the platform REST APIs directly, with no SDK.

## Trimming and Native AOT

| Package | `IsAotCompatible` | Notes |
|---|---|---|
| `Homeostat` | Yes | Covered by the Native AOT smoke test |
| `Homeostat.AspNetCore` | Yes | Endpoints, dashboard, Slack and Teams endpoints covered by the smoke test |
| `Homeostat.HealthChecks` | Yes | |
| `Homeostat.Http` | Yes | Webhook, Slack, Teams, PagerDuty and Opsgenie notifiers covered by the smoke test |
| `Homeostat.Caching`, `Homeostat.Kubernetes`, `Homeostat.Azure` | Yes | Compiled and analyzed in the smoke test |
| `Homeostat.Grpc`, `Homeostat.Polly`, `Homeostat.Redis`, `Homeostat.MongoDB`, `Homeostat.ServiceBus`, `Homeostat.RabbitMQ`, `Homeostat.Kafka`, `Homeostat.Artemis`, `Homeostat.FeatureManagement`, `Homeostat.OpenFeature` | Yes | Homeostat's code is analyzed; whether the application publishes with Native AOT also depends on the client library |
| `Homeostat.EntityFrameworkCore` | No | EF Core's own Native AOT support is limited (compiled models, precompiled queries, still experimental) |
| `Homeostat.Testing` | Yes | Meant for test projects |
| `Homeostat.Aspire.Hosting` | No | Runs in the Aspire app host, which is not trimmed |
| `Homeostat.Cli` | No | A .NET tool |
| `Homeostat.Templates` | No | Project templates, no code |
| Analyzers | No | Bundled in `Homeostat`, run in the compiler |

See [Trimming and Native AOT](native-aot.md) for what is checked and what to watch for.
