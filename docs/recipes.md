# Recipes

Short solutions for common scenarios, to copy and adapt. Each one states the problem, the configuration and what to
watch for. Code marked *(your code)* stands for your own logic.

- [Fail over to a backup provider](#fail-over-to-a-backup-provider)
- [Ask before failing over](#ask-before-failing-over)
- [Serve cached data until the provider is back](#serve-cached-data-until-the-provider-is-back)
- [Do not heal symptoms of a shared failure](#do-not-heal-symptoms-of-a-shared-failure)
- [Post to a team chat](#post-to-a-team-chat)
- [Drain a growing backlog](#drain-a-growing-backlog)
- [Reload configuration](#reload-configuration)
- [Verify with a direct probe](#verify-with-a-direct-probe)
- [Pause during deployments](#pause-during-deployments)
- [Observe before acting](#observe-before-acting)
- [Unit test an action](#unit-test-an-action)
- [More complete examples](#more-complete-examples)

---

## Fail over to a backup provider

**Problem:** an external data provider stops answering; recreating the client sometimes helps,
otherwise you want to switch to a secondary provider.

```csharp
.AddCondition("weather-feed-down", c => c
    .ForSource("weather-feed")
    .SustainedFor(TimeSpan.FromSeconds(30))
    .Heal(p => p
        .With<RenewFeedClientAction>()
        .Then<SwitchToBackupProviderAction>()))
```

Make the health check report `Degraded` while serving from the backup. The default clear rule clears a condition
on any signal that does not trigger it, so `Degraded` clears a condition that triggers on `Unhealthy` and the run ends
as `Healed`.
Full code: [`samples/Homeostat.Samples.WeatherFeed`](https://github.com/engineering87/Homeostat/tree/main/samples/Homeostat.Samples.WeatherFeed).

---

## Ask before failing over

**Problem:** renewing the client is harmless, but failing over changes the data users see: someone should
agree first.

```csharp
.Heal(p => p
    .With<RenewFeedClientAction>()
    .Then<SwitchToBackupProviderAction>().RequireApproval(TimeSpan.FromMinutes(10)))
```

```csharp
app.MapHomeostatControl("operations");
```

Combine it with the [webhook notifier](notifications.md), whose `ApprovalRequested` event carries the
request id, so the person on call gets the request where they already are. See
[Human in the loop](healing-plans.md#human-in-the-loop-requireapproval).

---

## Serve cached data until the provider is back

**Problem:** while the forecast provider is down, serve the last known forecast, and go back to live data
once the provider has been stable for a while.

```csharp
.AddCondition("forecast-down", c => c
    .ForSource("forecast")
    .SustainedFor(TimeSpan.FromSeconds(30))
    .ClearAfter(TimeSpan.FromMinutes(2))
    .Heal(p => p.TurnOnSwitch("serve-cached-forecast")))
```

The `forecast` health check must call the provider directly, not through the cached path, otherwise the switch
would make it healthy and the condition would clear at once. See
[switches](actions.md#turnonswitchname-and-ihomeostatswitches).

---

## Do not heal symptoms of a shared failure

**Problem:** when the outbound network fails, every HTTP client fails too, and each condition would start
its own plan.

```csharp
.AddCondition("network-down", c => c
    .ForSource("network")
    .Heal(p => p.With<ResetNetworkClientAction>()))
.AddCondition("forecast-failing", c => c
    .ForSource("http:forecast")
    .SuppressedBy("network-down")
    .Heal(p => p.With("renew-forecast", sp => sp.GetRequiredService<ForecastClient>().Renew())))
.AddCondition("air-quality-failing", c => c
    .ForSource("http:air-quality")
    .SuppressedBy("network-down")
    .Heal(p => p.With("renew-air-quality", sp => sp.GetRequiredService<AirQualityClient>().Renew())))
```

While `network-down` is pending or active, the two client conditions are reported as suppressed and their plans
wait.
See [Causes and symptoms](conditions.md#causes-and-symptoms-suppressedby).

---

## Post to a team chat

**Problem:** the team wants to know when Homeostat acts, without reading logs.

```csharp
.AddWebhookNotifications(o =>
{
    o.Url = new Uri(builder.Configuration["Homeostat:ChatWebhookUrl"]!);
    o.CreatePayload = e => new JsonObject { ["text"] = $"[{e.Application}] {e.Summary}" };
})
.AddAuditLog("logs/homeostat-{date}.jsonl")
```

The chat gets activations, outcomes and approval requests; the audit log keeps everything. See
[Notifications and audit](notifications.md).

---

## Drain a growing backlog

**Problem:** a background worker produces thumbnails; when the queue keeps growing, you want to raise
its parallelism, and as a last resort pause non-essential producers.

```csharp
// The worker reports its backlog as a signal.
signals.TryPublish("thumbnail-queue",
    pending > 5_000 ? SignalSeverity.Unhealthy : SignalSeverity.Healthy,
    $"pending={pending}");
```

```csharp
.AddCondition("thumbnail-backlog", c => c
    .ForSource("thumbnail-queue")
    .SustainedFor(TimeSpan.FromMinutes(2))
    .Heal(p => p
        .With<IncreaseWorkerParallelismAction>()
            .VerificationTimeout(TimeSpan.FromMinutes(3))   // applies to the step before it
        .Then<PausePreviewGenerationAction>()
            .VerificationTimeout(TimeSpan.FromMinutes(3))))
```

```csharp
public sealed class IncreaseWorkerParallelismAction(ThumbnailWorkerSettings settings) : IHealingAction
{
    public Task ExecuteAsync(HealingContext context, CancellationToken cancellationToken)
    {
        settings.MaxParallelism = Math.Min(settings.MaxParallelism * 2, 16);   // (your code)
        return Task.CompletedTask;
    }
}
```

A backlog drains slowly: give verification enough time. The condition clears only when the queue drops below the
threshold.

---

## Reload configuration

**Problem:** a component reads settings that can go stale (a rotated endpoint, a feature flag);
reloading configuration fixes it.

```csharp
.Heal(p => p.ReloadConfiguration())
```

A built-in action that calls `IConfigurationRoot.Reload()`. Components that read options through
`IOptionsMonitor<T>` see the new values after the reload. See [Actions](actions.md#reloadconfiguration).

---

## Verify with a direct probe

**Problem:** your health checks run every minute, but you want to know within seconds whether the
action worked.

Implement `IHealingVerifier` with a direct check and attach it to the plan with `UseVerifier<T>()`.
See [Custom verifiers](healing-plans.md#custom-verifiers) for a complete example.

---

## Pause during deployments

**Problem:** during a rolling deployment, health checks fail on purpose and you do not want
Homeostat to react.

From the pipeline, pause **with a time limit**, so healing comes back even if the pipeline fails before its last
step. With the [`homeostat` tool](tools.md), which calls the control endpoints of [Homeostat.AspNetCore](aspnetcore.md):

```bash
homeostat pause --for 20m            # resumes by itself after 20 minutes
./deploy.sh
homeostat resume                     # resume early when the deployment went well
```

From code, for example a deployment hook inside the application, pass an end time to `PauseAsync`, for the
same reason:

```csharp
public sealed class DeploymentHook(IHomeostatControl control, TimeProvider time)
{
    public ValueTask BeginAsync() => control.PauseAsync(time.GetUtcNow().AddMinutes(20), by: "deployment");   // never left paused by mistake
    public ValueTask EndAsync()   => control.ResumeAsync();
}
```

With a shared store the pause applies to every instance, so one hook or one `homeostat pause` is enough.

When deployments happen at fixed times, declare a [maintenance window](guardrails.md#maintenance-windows) instead:
nobody has to remember to pause.

```csharp
.AddMaintenanceWindow("weekly-release", w => w
    .Daily(new TimeOnly(22, 0), TimeSpan.FromHours(1))
    .On(DayOfWeek.Wednesday))
```

Keep a pause without an end time (`PauseAsync()`) for incidents that people handle by hand, and resume when they are done.

---

## Observe before acting

**Problem:** you are not sure yet how to fix a problem, but you want to know how often it happens.

Declare the condition without `Heal(...)`: it is tracked, logged and visible through `IHomeostatControl` (and the
status endpoint and dashboard), but it never acts.

```csharp
.AddCondition("air-quality-slow", c => c
    .ForSource("air-quality")
    .WhenSeverityAtLeast(SignalSeverity.Degraded)
    .SustainedFor(TimeSpan.FromMinutes(2)))
```

---

## Unit test an action

Actions are plain classes. With `HealingContextFactory` from
[Homeostat.Testing](testing.md#unit-testing-actions) you can call them directly:

```csharp
[Fact]
public async Task Renew_unsticks_the_client()
{
    var client = new WeatherFeedClient();
    client.SimulateStuckClient();
    var action = new RenewFeedClientAction(client, NullLogger<RenewFeedClientAction>.Instance);   // sample version, which also takes a logger

    await action.ExecuteAsync(HealingContextFactory.Create(), CancellationToken.None);

    Assert.False(client.IsStuck);
}
```

To test the whole loop (condition, plan, verification), use `HomeostatTestHost`: see [Testing](testing.md).

---

## More complete examples

- [`samples/Homeostat.Samples.WeatherFeed`](https://github.com/engineering87/Homeostat/tree/main/samples/Homeostat.Samples.WeatherFeed): an ASP.NET Core application
  with a health check, an escalating plan, approvals and the endpoints.
- [From architecture to configuration](architecture-examples.md): three systems, a forecast API, a telemetry
  ingestion service and a modular monolith, configured from what their teams know about them, with the tests that
  check each decision.
- [`samples/Homeostat.Samples.Worker`](https://github.com/engineering87/Homeostat/tree/main/samples/Homeostat.Samples.Worker): a worker service without ASP.NET Core,
  with a restartable background service.
