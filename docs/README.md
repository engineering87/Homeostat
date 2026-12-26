# Homeostat documentation

The map of Homeostat's documentation, for developers adding it to an application and for the people who operate
it. If you are new to Homeostat, read the pages under Learn first, then the reference pages you need. The same pages,
with search and the API reference generated from the XML documentation, are published at
<https://engineering87.github.io/Homeostat/>.

## Learn

| Step | Page | You will learn |
|---|---|---|
| 1 | [Why Homeostat](why-homeostat.md) | The gap it fills, how it compares with Polly, health checks and probes, platform auto-heal and incident automation, and when not to use it |
| 2 | [Getting started](getting-started.md) | Install, write your first action, watch the dry-run, then let it act; start from a preset |
| 3 | [Concepts](concepts.md) | The mental model and the vocabulary used everywhere else |
| 4 | [From architecture to configuration](architecture-examples.md) | Three worked examples, from what a team knows about its system to conditions, plans and the tests that check them |

## Reference

### Core

| Page | Covers |
|---|---|
| [Signals](signals.md) | `Signal`, severities, source names, `ISignalPublisher`, health checks as signals |
| [Detectors](detectors.md) | Ready-made signals: [starter presets](detectors.md#starter-presets), thread pool, memory, exceptions, HTTP and gRPC clients, [call signals for any client](detectors.md#signals-from-any-client-call-signals), Polly circuit breakers, any metric, custom detectors |
| [Conditions](conditions.md) | Filters, thresholds, `SustainedFor`, `ClearAfter`, `SuppressedBy`, values, trends, anomalies, occurrences, composites |
| [Healing plans](healing-plans.md) | Escalation, human approval, compensation, backoff, once per cluster, verification, outcomes |
| [Actions](actions.md) | Built-in actions, restartable background services, switches for degraded mode, inline lambdas, action classes |
| [Guardrails](guardrails.md) | Dry-run, budget, cooldown, concurrency, timeouts, kill switch, maintenance windows, all options |
| [Persistence and clusters](persistence-and-clusters.md) | File and Redis stores, shared pause, switches and approvals, several instances, plans that run once per cluster, custom stores and coordinators |

### Integrations

| Page | Covers |
|---|---|
| [Integrations](integrations.md) | Probes, databases (ADO.NET, [Entity Framework Core](integrations.md#entity-framework-core)) and pool exhaustion, MongoDB, Redis, [gRPC clients](integrations.md#grpc-clients), caches, alerts from monitoring, feature flags, Polly circuit isolation and chaos, .NET Aspire |
| [Message brokers](messaging.md) | Azure Service Bus, RabbitMQ, Kafka and ActiveMQ Artemis: backlog, dead letters, lag; pausing consumers |
| [Cloud and orchestrators](cloud.md) | Restart the application, Kubernetes and Azure actions, permissions |

### Operations

| Page | Covers |
|---|---|
| [ASP.NET Core endpoints](aspnetcore.md) | Status and control endpoints, dashboard, Slack and Teams approvals, Homeostat as a health check |
| [Notifications and audit](notifications.md) | Audit log, webhook, PagerDuty and Opsgenie incidents, Slack and Microsoft Teams |
| [Observability](observability.md) | Log messages, traces, metrics, `IHomeostatControl`, observers |
| [Tools](tools.md) | `homeostat` command-line tool, `dotnet new` templates |
| [Security](security.md) | Hardening checklist: endpoint policies, tokens and signatures, platform permissions, rollout |
| [Security practices](security-practices.md) | How the project itself is built and released securely, against the OpenSSF Best Practices criteria |
| [Rolling out to production](production-rollout.md) | From observing to acting on its own, in stages: what to measure, when to move on, how to take Homeostat out |

### Advanced

| Page | Covers |
|---|---|
| [Learning and foresight](intelligence.md) | Predictive conditions, adaptive plans, signal recording and replay, coverage reports |
| [Configuration](configuration.md) | Conditions and plans in `appsettings.json`, applied at runtime |
| [Testing](testing.md) | Scenario tests with simulated time, approvals, fault injection, replay, unit testing actions |
| [Trimming and Native AOT](native-aot.md) | What works in trimmed and AOT-compiled applications, and how it is checked |
| [Performance](performance.md) | What publishing a signal, the engine and the HTTP handler cost, measured |
| [Analyzers](analyzers.md) | Build-time checks included in the `Homeostat` package |

## Practice

| Page | Covers |
|---|---|
| [Recipes](recipes.md) | Fail over (with approval), cached mode, shared failures, chat notifications, backlogs, configuration, deployments, testing |
| [FAQ & troubleshooting](faq.md) | Why it did or did not act, scaling out, failures of Homeostat itself |

## Project

| Page | Covers |
|---|---|
| [Packages](packages.md) | Every package: what it adds, how to install it, its entry points, Native AOT compatibility |
| [Versioning](versioning.md) | Semantic versioning from 1.0, what counts as a breaking change, support window |
| [Platforms](platforms.md) | Supported .NET and operating systems, minimum client library versions, Native AOT per package |
| [Roadmap](ROADMAP.md) | What is planned and what is out of scope |
| [Design notes](design.md) | Architecture, pipeline, threading model and design principles |
| [Design decisions](decisions.md) | Behavior chosen on purpose after reviews, why, and the tests that guard it: read before changing it |
