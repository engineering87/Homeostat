using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Redis;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.Options;

namespace Homeostat.Tests;

/// <summary>
/// The runs Homeostat keeps: the run id shared by a run, its steps and its record in every store; records written by an
/// older version; and a run stopped before its first step, which starts no cooldown.
/// </summary>
public class RunHistoryTests
{
    private static Task<HomeostatTestHost> StartInstanceAsync(string instance, IHomeostatStore store, Action<HomeostatBuilder>? configure = null)
        => HomeostatTestHost.StartAsync(
            h =>
            {
                h.UseStore(_ => store).Configure(o =>
                {
                    o.InstanceId = instance;
                    o.ControlRefreshInterval = TimeSpan.FromSeconds(5);
                });
                configure?.Invoke(h);
            },
            options: new HomeostatTestHostOptions { AutoAdvanceStep = null });

    // ---------------------------------------------------------------- the run id

    [Fact]
    public async Task Steps_and_run_share_the_run_id_and_the_run_names_its_instance()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .Configure(o => o.InstanceId = "web-7")
            .AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }).UseVerifier<EngineTests.AlwaysHealedVerifier>())));

        host.Publish("feed", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("feed-down");

        Assert.Equal("web-7", run.Instance);
        Assert.False(string.IsNullOrEmpty(run.RunId));
        Assert.All(run.Steps, s => Assert.Equal(run.RunId, s.RunId));
    }

    [Fact]
    public async Task A_stored_run_carries_the_run_id_of_its_result_and_events()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }))));

        host.Publish("feed", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("feed-down");

        Assert.Equal(run.RunId, HealingRunRecord.From(run, "a").RunId);
        IReadOnlyList<HealingRunRecord> stored = [];
        await PollyControlTests.WaitUntilAsync(() => (stored = host.Control.GetRecentRunsAsync().AsTask().GetAwaiter().GetResult()).Count > 0);
        Assert.Equal(run.RunId, Assert.Single(stored).RunId);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    [InlineData("redis")]
    public async Task Every_store_keeps_the_run_id_of_a_run(string kind)
    {
        var record = new HealingRunRecord
        {
            RunId = "run-42",
            ConditionName = "feed-down",
            Outcome = HealingRunOutcome.Healed,
            StartedAt = DateTimeOffset.Parse("2026-11-04T10:00:00Z"),
            CompletedAt = DateTimeOffset.Parse("2026-11-04T10:01:00Z"),
            Steps = [new HealingStepRecord { Name = "renew", Succeeded = true, Verification = VerificationOutcome.Healed }],
            Instance = "a",
        };

        switch (kind)
        {
            case "memory":
            {
                var store = new InMemoryHomeostatStore();
                await store.AppendRunAsync(record, 10);
                Assert.Equal("run-42", Assert.Single(await store.GetRecentRunsAsync(10)).RunId);
                break;
            }

            case "file":
            {
                var path = Path.Combine(Path.GetTempPath(), $"homeostat-runid-{Guid.NewGuid():N}.json");
                try
                {
                    using (var store = new FileHomeostatStore(path))
                    {
                        await store.AppendRunAsync(record, 10);
                    }

                    Assert.Contains("run-42", await File.ReadAllTextAsync(path));
                    using var reopened = new FileHomeostatStore(path);   // read back from the file, not from memory
                    Assert.Equal("run-42", Assert.Single(await reopened.GetRecentRunsAsync(10)).RunId);
                }
                finally
                {
                    File.Delete(path);
                    File.Delete(path + ".lock");
                }

                break;
            }

            default:
            {
                using var redis = RedisFixture.Connect();
                var store = new RedisHomeostatStore(redis, Options.Create(new RedisStoreOptions { KeyPrefix = RedisFixture.Prefix() }), Options.Create(new HomeostatOptions()));
                await store.AppendRunAsync(record, 10);
                Assert.Equal("run-42", Assert.Single(await store.GetRecentRunsAsync(10)).RunId);
                break;
            }
        }
    }

    [Fact]
    public void A_run_stored_before_the_run_id_was_recorded_reads_with_a_null_run_id()
    {
        const string old = """{"conditionName":"feed-down","outcome":"Healed","startedAt":"2026-11-04T10:00:00+00:00","completedAt":"2026-11-04T10:01:00+00:00","steps":[],"instance":"a"}""";
        var run = System.Text.Json.JsonSerializer.Deserialize(old, RedisJsonContext.Default.HealingRunRecord)!;
        Assert.Null(run.RunId);
        Assert.Equal("feed-down", run.ConditionName);
    }

    // ---------------------------------------------------------------- a run that did nothing

    [Fact]
    public async Task A_run_stopped_before_its_first_step_does_not_start_the_cooldown()
    {
        var store = new GateStore();
        HomeostatTestHost? self = null;
        var pauseOnce = 1;
        store.OnRecentRuns = async () =>
        {
            // Paused between the start of the run and its first step.
            if (Interlocked.Exchange(ref pauseOnce, 0) == 1)
            {
                await self!.Control.PauseAsync(by: "on-call");
            }
        };

        await using var host = await StartInstanceAsync("a", store, h => h
            .Configure(o => o.DryRun = false)
            .AddCondition("feed-down", c => c.ForSource("feed")
                .Heal(p => p.With("switch-to-backup", (_, _) => Task.CompletedTask)
                    .UseVerifier<EngineTests.AlwaysHealedVerifier>()
                    .Adaptive()
                    .Cooldown(TimeSpan.FromHours(1)))));
        self = host;
        await PollyControlTests.WaitUntilAsync(() => !host.Control.IsPaused);

        var first = host.WaitForRunAsync("feed-down", TimeSpan.FromSeconds(20));
        host.Publish("feed", SignalSeverity.Unhealthy);
        var run = await first;
        Assert.Equal(HealingRunOutcome.Paused, run.Outcome);
        Assert.Empty(run.Steps);
        Assert.Null((await store.GetPlanStateAsync("a/feed-down")).LastRunEndedAt);

        // Resumed (decided after the pause): the next triggering signal starts the plan at once, not an hour later.
        host.Time.Advance(TimeSpan.FromSeconds(1));
        await host.Control.ResumeAsync("on-call");
        Assert.False(host.Control.IsPaused);
        host.Publish("feed", SignalSeverity.Unhealthy);
        await PollyControlTests.WaitUntilAsync(() => host.CompletedRuns.Count >= 2);
        Assert.Equal(HealingRunOutcome.Healed, host.CompletedRuns[1].Outcome);
    }

    // ---------------------------------------------------------------- run records without steps

    [Fact]
    public async Task A_run_record_without_steps_does_not_break_adaptive_plans_nor_the_coverage_report()
    {
        var store = new InMemoryHomeostatStore();
        var at = DateTimeOffset.Parse("2020-03-01T09:00:00Z");
        await store.AppendRunAsync(
            new HealingRunRecord { ConditionName = "feed-down", Outcome = HealingRunOutcome.NotHealed, StartedAt = at, CompletedAt = at, Steps = null! },
            50);

        await using var host = await StartInstanceAsync("a", store, h => h
            .Configure(o => o.DryRun = false)
            .AddCondition("feed-down", c => c.ForSource("feed")
                .Heal(p => p.With("switch-to-backup", (_, _) => Task.CompletedTask)
                    .UseVerifier<EngineTests.AlwaysHealedVerifier>()
                    .Adaptive(minimumAttempts: 1))));
        await PollyControlTests.WaitUntilAsync(() => !host.Control.IsPaused);

        var running = host.WaitForRunAsync("feed-down", TimeSpan.FromSeconds(20));
        host.Publish("feed", SignalSeverity.Unhealthy);
        Assert.Equal(HealingRunOutcome.Healed, (await running).Outcome);

        var coverage = await host.Control.GetCoverageAsync(at.AddHours(-1));
        Assert.Contains("switch-to-backup", coverage.Conditions.Single(c => c.Name == "feed-down").StepsRun);
    }
}
