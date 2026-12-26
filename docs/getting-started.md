# Getting started

This tutorial adds a self-healing loop to an ASP.NET Core application in about five minutes. It is written for .NET
developers who have not used Homeostat before.

The scenario: your application reads data from an external weather feed. Sometimes the feed client gets stuck and
has to be recreated. You will install the packages, write an action, register a condition, watch the dry-run, and
then let Homeostat act.

> [!TIP]
> The complete code of this tutorial is in
> [`samples/Homeostat.Samples.WeatherFeed`](https://github.com/engineering87/Homeostat/tree/main/samples/Homeostat.Samples.WeatherFeed); for a worker service without
> ASP.NET Core, see [`samples/Homeostat.Samples.Worker`](https://github.com/engineering87/Homeostat/tree/main/samples/Homeostat.Samples.Worker).

## See it react first (optional)

Before writing any code, a project template shows the whole loop in a few minutes:

```bash
dotnet new install Homeostat.Templates::1.0.0-rc.2
dotnet new homeostat-webapi --name TryHomeostat
cd TryHomeostat
dotnet run
```

The application listens on `http://localhost:5080`, with the Homeostat dashboard at `/homeostat/dashboard`. Its
`/regions` endpoint reads from a simulated reference data provider. Make the provider fail:

```bash
curl -X POST http://localhost:5080/simulate/outage
```

Within about 20 seconds of failed health checks, the condition activates. Homeostat starts in dry-run, so it only logs
what it would do:

```text
warn: Homeostat.Engine.HomeostatEngine[0]
      Condition reference-data-down is active (source reference-data, severity Unhealthy).
warn: Homeostat.Engine.HealingRunner[0]
      [dry-run] Condition reference-data-down: step 1/2 would execute renew-client.
warn: Homeostat.Engine.HealingRunner[0]
      [dry-run] Condition reference-data-down: step 2/2 would execute Turn on switch 'serve-cached-reference-data'.
```

Stop the application, start it with `dotnet run -- --Homeostat:DryRun=false` and make the provider fail again. This
time Homeostat renews the client. Once the provider has been healthy for 15 seconds, the condition clears and the run is
reported as `healed by renew-client`. The template uses short times so that you can watch it work; its comments say
what to start from in production. The condition, its plan and the endpoints are all in `Program.cs`. The worker
template (`dotnet new homeostat-worker`) is described in [Tools](tools.md#project-templates).

The rest of this page builds the same loop, step by step, in your own application.

## 1. Install

```bash
dotnet add package Homeostat --prerelease
dotnet add package Homeostat.HealthChecks --prerelease
```

`--prerelease` is needed while the current version is a release candidate (`1.0.0-rc.2`); drop it once 1.0.0 is
published. See [Versioning](versioning.md). The examples below need `using Homeostat;`,
`using Homeostat.Healing;` (for `IHealingAction`) and `using Microsoft.Extensions.Diagnostics.HealthChecks;` (for
the health check).

## 2. Have a health check

Homeostat needs **signals** to know how your application is doing. The easiest source is a health check, which
your application may already have. `WeatherFeedClient` stands for your own client; to follow along in a new project,
a minimal one is enough:

```csharp
public sealed class WeatherFeedClient
{
    public bool IsStuck { get; set; }      // set it to true to simulate the fault
    public void Renew() => IsStuck = false;
}
```

```csharp
public sealed class WeatherFeedHealthCheck(WeatherFeedClient client) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        => Task.FromResult(client.IsStuck
            ? HealthCheckResult.Unhealthy("Weather feed is not responding.")
            : HealthCheckResult.Healthy());
}
```

```csharp
builder.Services.AddSingleton<WeatherFeedClient>();
builder.Services.AddHealthChecks()
    .AddCheck<WeatherFeedHealthCheck>("weather-feed");   // "weather-feed" becomes the signal source
```

## 3. Write a healing action

An action is what Homeostat does to fix the problem. It is a plain class resolved from dependency injection for each
run, so its constructor can take any service.

```csharp
public sealed class RenewFeedClientAction(WeatherFeedClient client) : IHealingAction
{
    public Task ExecuteAsync(HealingContext context, CancellationToken cancellationToken)
    {
        client.Renew();
        return Task.CompletedTask;
    }
}
```

The plan builder registers the action (as transient) unless you registered it yourself.

## 4. Register a condition and its plan

```csharp
builder.Services
    .AddHomeostat(h => h
        .AddCondition("weather-feed-down", c => c
            .ForSource("weather-feed")
            .SustainedFor(TimeSpan.FromSeconds(30))
            .Heal(p => p.With<RenewFeedClientAction>())))
    .AddHealthCheckSignals(o => o.Interval = TimeSpan.FromSeconds(10));
```

Read it as a sentence:

> *When `weather-feed` has been unhealthy for at least 30 seconds, run `RenewFeedClientAction`,
> then check whether the feed recovered.*

Two details matter here:

- `ForSource("weather-feed")` matches the health check name, case included.
- `AddHealthCheckSignals` runs the health checks every 10 seconds, more often than the 30-second window. The condition
  activates on the first unhealthy signal that arrives once 30 seconds have passed, so **keep the signal period
  shorter than `SustainedFor`**, or activation comes later than you expect.

## 5. Watch the dry-run

To make the feed fail while you follow along, map an endpoint that breaks it, before `app.Run()`:

```csharp
app.MapPost("/break", (WeatherFeedClient client) => { client.IsStuck = true; });   // for this tutorial only
```

Run the application and call it (`curl -X POST http://localhost:5000/break`, with the port printed at startup).
Homeostat starts in **dry-run**: it detects the problem and logs what it would do, without doing it.

```text
warn: Homeostat.Engine.HomeostatEngine
      Condition weather-feed-down is active (source weather-feed, severity Unhealthy).
warn: Homeostat.Engine.HealingRunner
      [dry-run] Condition weather-feed-down: step 1/1 would execute RenewFeedClientAction.
```

Use the dry-run to check that conditions activate when you expect, and only then.

## 6. Let it act

When the dry-run decisions look right, turn it off:

```csharp
.AddHomeostat(h => h
    .Configure(o => o.DryRun = false)
    .AddCondition(/* as before */))
```

Now the same fault produces:

```text
warn: Condition weather-feed-down is active (source weather-feed, severity Unhealthy).
warn: Condition weather-feed-down: executing step 1/1 RenewFeedClientAction.
info: Condition weather-feed-down cleared.
info: Condition weather-feed-down: healed by RenewFeedClientAction.
```

Homeostat ran the action, received a healthy result from the health check, and the default verifier reported the
condition as healed.

## 7. Add an escalation step (optional)

Renewing the client does not help when the primary provider itself is down. Add a second step: it runs only when
the first one is verified as **not healed**, or when the first action fails (throws or times out).
`SwitchToBackupProviderAction` is an action class you write, like `RenewFeedClientAction`:

```csharp
.Heal(p => p
    .With<RenewFeedClientAction>()
    .Then<SwitchToBackupProviderAction>())
```

## 8. See what it is doing (optional)

With the `Homeostat.AspNetCore` package (`dotnet add package Homeostat.AspNetCore --prerelease`), one line maps a
status endpoint:

```csharp
// Who may see Homeostat's state: here, users with the "operations" role.
builder.Services.AddAuthorization(o => o.AddPolicy("operations", p => p.RequireRole("operations")));

var app = builder.Build();
app.UseAuthorization();
app.MapHomeostatStatus("operations");   // GET /homeostat/status: conditions, runs, approvals, budget
```

`"operations"` is the name of an [authorization policy](https://learn.microsoft.com/aspnet/core/security/authorization/policies)
of your application, defined above; the application also needs authentication (JWT bearer, cookies, ...) so that
users have roles. The endpoint reveals internal details, so Homeostat asks for a policy (for a local experiment,
`MapHomeostatStatus(allowAnonymous: true)`). The control endpoints (pause, resume, approvals, switches) and the
dashboard (`MapHomeostatDashboard`, a page with one-click approvals) are described in
[ASP.NET Core endpoints](aspnetcore.md), and the `homeostat` command-line tool in [Tools](tools.md).

## Start from a preset (optional)

The steps above build one condition for one dependency. For the problems almost every application can have, a
preset registers the usual detectors and a condition for each in one line: thread pool starvation, memory pressure
and exception rate, plus the server error rate and latency in a web API.

```csharp
builder.Services.AddHomeostat(h => h
    .AddWebApiDefaults()                       // or AddWorkerDefaults() in a worker service
    .AddCondition("weather-feed-down", c => c  /* as before */));
```

Preset conditions only observe: they show up in the logs and the status endpoint, and act only once you give them a
plan, for example `AddWebApiDefaults(d => d.ServerErrors.Heal(p => p.TurnOnSwitch("serve-cached-forecast")))`. The
list of conditions and how to change them is in [Detectors](detectors.md#starter-presets).

## Where to go next

- [Concepts](concepts.md): the model behind what you built.
- [Guardrails](guardrails.md): budgets, cooldowns and the kill switch.
- [Healing plans](healing-plans.md#human-in-the-loop-requireapproval): let a person approve risky steps.
- [Notifications and audit](notifications.md): tell the team, keep a record.
- [Recipes](recipes.md): more scenarios, ready to adapt.
- [Security](security.md): before turning dry-run off in production.
- [Rolling out to production](production-rollout.md): the stages from observing to acting on its own.
- [FAQ & troubleshooting](faq.md): if something did not happen the way you expected.
