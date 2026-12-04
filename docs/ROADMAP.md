# Roadmap

What ships in Homeostat 1.0 and what is planned after it, organized in waves. Everything checked below ships in
1.0.0, now available as a release candidate (`1.0.0-rc.2`); unchecked items arrive in minor versions under the
compatibility rules of [Versioning](versioning.md). The roadmap is indicative and changes with feedback: open an issue
to discuss priorities.

## Core (1.0)

**Core loop and safety**
- [x] Signals, conditions (`SustainedFor`, `ClearAfter`, `SuppressedBy`), healing plans with escalation and three-outcome verification
- [x] Guardrails: dry-run by default, action budget, cooldown with backoff, concurrency limit, timeouts, kill switch, timed pause, maintenance windows
- [x] Human approval for risky steps, compensating actions (`UndoWith`), automatic switch reset

**Production foundations (wave 1)**
- [x] Persistent state: `IHomeostatStore` with in-memory, file and Redis stores; fail-closed behavior
- [x] Several instances: `IHomeostatCoordinator`, plans that run once per cluster with renewed leases, shared budget and history (`Homeostat.Redis`)
- [x] Any `System.Diagnostics.Metrics` instrument as a signal, with presets for server errors and latency
- [x] Advanced conditions: values, trends, anomalies, occurrences, composites
- [x] Conditions and plans from configuration, applied at runtime

**Signals, actions, operations**
- [x] Health checks, thread pool, memory, exceptions, HTTP clients, Polly circuit breakers
- [x] Inline and class actions, restart a hosted service, reload configuration, switches
- [x] Status and control endpoints, Homeostat health check, webhook notifier, audit log, traces and metrics
- [x] `Homeostat.Testing`: in-memory host with simulated time, approvals, fault injection

## Wave 2: integrations where .NET applications break

- [x] Probes: any number or round trip as a signal, concurrent, with timeouts and no pile-up (`AddProbe`, `AddLatencyProbe`)
- [x] Databases (in the core package): connectivity and latency probes for any ADO.NET provider, transient error tagging, pool reset actions
- [x] Redis client health signals: ping round trip and connection events
- [x] Caches (`Homeostat.Caching`): memory cache hit ratio; HybridCache, distributed and memory cache purge actions
- [x] Feature flags as degradation (`Homeostat.FeatureManagement`, `Homeostat.OpenFeature`), driven by switches with change events
- [x] Polly: circuit isolation from plans and by hand; chaos strategies enabled by switches for game days
- [x] Alert ingestion (Prometheus Alertmanager, Grafana, Azure Monitor, generic signals) as signals
- [x] Message brokers: recipes with probes for Azure Service Bus, RabbitMQ and Kafka
- [x] Native broker packages (`Homeostat.ServiceBus`, `Homeostat.RabbitMQ`, `Homeostat.Kafka`, `Homeostat.Artemis`): backlog, consumers, dead-letter, lag and broker connection signals; pause and resume of consumers (`PauseConsumer`, `PauseGate`)
- [x] MongoDB (`Homeostat.MongoDB`): ping, primary availability, connection pool exhaustion, replication lag
- [x] Pool exhaustion signals for providers without metrics: any event counter as a signal, SqlClient pool preset
- [x] .NET Aspire hosting integration (`Homeostat.Aspire.Hosting`): dashboard link, Pause and Resume healing commands
- [x] Entity Framework Core (`Homeostat.EntityFrameworkCore`): command failures and latency of a `DbContext`, connectivity probe
- [x] gRPC clients (`Homeostat.Grpc`): failures and latency judged on the gRPC status, streaming calls included
- [x] Call signals for any client (`AddCallSignals`, `CallRecorder`): SDKs, TCP protocols, services without an integration

## Wave 3: operations and developer experience

- [x] Embedded dashboard (`MapHomeostatDashboard`): status, history, one-click approvals, switches, pause
- [x] Incidents in PagerDuty and Opsgenie (Jira Service Management); Slack notifications with interactive approvals; Microsoft Teams cards
- [x] `homeostat` command-line tool (`Homeostat.Cli`) and `dotnet new` templates (`Homeostat.Templates`)
- [x] [Build-time analyzers](analyzers.md) (unawaited inline actions, conditions without a source, ignored cancellation, anonymous endpoints, unsafe worker restarts)
- [x] Grafana dashboard and state gauges; worker service sample
- [x] Trend and anomaly rules from configuration
- [x] `RestartableBackgroundService`: safe restarts of stuck or crashed workers, with `AddBackgroundServiceSignals`
- [x] Interactive approvals in Microsoft Teams, through an outgoing webhook (`MapHomeostatTeamsCommands`)
- [ ] Approvals from incident tools
- [x] Documentation site, with the API reference
- [ ] Aspire and Kubernetes samples
- [x] Persisted condition history (`GetConditionHistoryAsync`, `GET /homeostat/history`, `homeostat history`, dashboard)

## Wave 4: cloud and orchestrators (separate packages, approval on by default)

- [x] Controlled self-restart through the host lifetime (`RestartApplication`), with a minimum uptime guard
- [x] Kubernetes (`Homeostat.Kubernetes`): restart this pod, rollout restart, scale a deployment, cordon the node; in-cluster REST, no SDK
- [x] Release rollback: back to the previous version of a Kubernetes deployment (`RollbackDeployment`) or of an App Service app deployed by a slot swap (`RollbackAppServiceSwap`), only for a recent release and never forward
- [x] Azure (`Homeostat.Azure`): restart App Service and VMs, Front Door origin failover, any Resource Manager operation
- [ ] Azure App Service plan scaling and Container Apps actions
- [ ] AWS: ECS tasks, Auto Scaling groups (needs SigV4 and the SDK credential chain)

## Wave 5: intelligence

- [x] Adaptive plans: steps ordered by measured success, approval steps as barriers (`Adaptive()`)
- [x] Predictive healing from trends (`WhenProjectedAbove`, `WhenProjectedBelow`, also from configuration)
- [x] Signal recording (`AddSignalRecording`) and replay (`HomeostatReplay`): "what would the plans have done yesterday?"
- [x] Coverage reports for game days (`GetCoverageAsync`, `GET /homeostat/coverage`, `homeostat coverage --fail-below`)
- [x] Seasonality-aware anomalies (`WhenSeasonallyHigh`, `WhenSeasonallyLow`): daily and weekly baselines kept in the store
- [x] Replay from the command line (`homeostat replay`) and coverage in the dashboard

## Toward 1.0

- [x] Public API recorded per package (`api/*.txt`) and checked by a test; API review for 1.0 (internal model types, outcome enums numbered from 1, sealed sink pipeline, consistent names)
- [x] Trimming and Native AOT compatibility: `IsAotCompatible` libraries, source-generated JSON, a Native AOT smoke test in CI
- [x] Published benchmarks of the overhead ([performance](performance.md)); per-signal engine work without allocations
- [x] SBOM and build provenance on every release, optional author signing, actions pinned by commit, OpenSSF Scorecard
- [x] Source names, status JSON with enums as names, `Canceled` spelling: last breaking adjustments before 1.0
- [x] Templates built in CI; Native AOT smoke test covering the Slack and Teams endpoints and the PagerDuty and Opsgenie notifiers
- [x] Adoption: starter presets (`AddWebApiDefaults`, `AddWorkerDefaults`) with observe-only conditions for the usual problems
- [x] [Rolling out to production](production-rollout.md): stages from observation to automatic steps, with what to measure and when to move on; the scope of one application stated in [Why Homeostat](why-homeostat.md#scope-one-application)
- [x] Trusted publishing to nuget.org: short-lived keys from the release workflow's identity, no stored API key
- [x] [Stable and preview packages](versioning.md#stable-and-preview-packages): gRPC, Entity Framework Core, caching, feature flag, Azure and Aspire packages ship with a `-preview` suffix until they are proven in production
- [ ] Package validation baseline set to the first published version (1.0.0-rc.2), once it is on NuGet
- [ ] .NET Foundation application

## Out of scope

- Per-call resilience (retries, timeouts, circuit breakers): use Polly.
- Infrastructure orchestration as such (operators, autoscalers): Homeostat drives them through actions, it does not replace them.
