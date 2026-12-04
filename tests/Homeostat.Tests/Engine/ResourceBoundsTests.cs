using System.Reflection;
using Homeostat.AspNetCore;
using Homeostat.Conditions;
using Homeostat.Http;
using Homeostat.Metrics;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Homeostat.Tests;

/// <summary>
/// What Homeostat keeps in memory must not grow with the traffic, the signal rate or the cardinality of what it
/// observes: every structure that grows with its input has a limit.
/// </summary>
/// <remarks>
/// Run alone (<see cref="MemoryMeasurements"/>): the retained memory is measured for the whole process, and the hosts of
/// tests running in parallel would count in it.
/// </remarks>
[Collection(nameof(MemoryMeasurements))]
public class ResourceBoundsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_window_keeps_a_bounded_number_of_points_whatever_the_signal_rate()
    {
        var series = new SignalSeries(TimeSpan.FromMinutes(5));
        var start = DateTimeOffset.Parse("2026-11-02T08:00:00Z");

        // A point every millisecond for 20 minutes, rising by 3 per minute: 300,000 points would be in the window.
        for (var i = 0; i < 1_200_000; i++)
        {
            var minutes = i / 60_000.0;
            series.Add(new Signal("queue", SignalSeverity.Healthy, start.AddMilliseconds(i)) { Value = 100 + (minutes * 3) });
        }

        Assert.True(series.Count <= SignalSeries.MaxPoints * 1.05, $"{series.Count} points kept");
        Assert.True(series.Count >= SignalSeries.MaxPoints / 2, $"only {series.Count} points kept");
        Assert.Equal(3, series.SlopePerMinute(5)!.Value, 3);
        Assert.Equal(100 + (1_199_999 / 60_000.0 * 3), series.Latest!.Value, 6);
    }

    [Fact]
    public void A_metric_with_a_high_cardinality_tag_tracks_a_bounded_number_of_series()
    {
        var watch = new MetricWatch("pool.connections", null, "pool", MetricStatistic.Last, [], null, null, null, null, null, minimumCount: 1);
        for (var i = 0; i < MetricWatch.MaxSeries * 2; i++)
        {
            watch.Record(1, null, InstrumentKind.ObservableUpDownCounter, $"user={i}");
        }

        var signal = watch.Collect(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10))!;
        Assert.Equal(MetricWatch.MaxSeries, signal.Value);
        Assert.Contains("tag combinations", signal.Message);
    }

    [Fact]
    public void Alerts_keep_a_bounded_number_of_firing_series()
    {
        using var state = new AlertState(new AlertIngestionOptions(), new NullPublisher(), new FakeTimeProvider());
        var observations = new List<AlertObservation>();
        for (var source = 0; source < 30; source++)
        {
            for (var key = 0; key < 2_000; key++)
            {
                observations.Add(new AlertObservation($"alerts:{source}", $"series-{key}", true, SignalSeverity.Unhealthy, null, "firing", new Dictionary<string, string>()));
            }
        }

        var accepted = state.Apply(observations);
        Assert.Equal(AlertState.MaxFiringSeries, accepted);
    }

    [Fact]
    public async Task Memory_does_not_grow_with_the_number_of_signals()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .Configure(o => o.DefaultCooldown = TimeSpan.FromMinutes(1))
            .AddCondition("queue-rising", c => c.ForSource("queue").WhenRisingFasterThan(50, TimeSpan.FromMinutes(10)).Heal(p => p.With("drain", _ => { })))
            .AddCondition("latency-anomaly", c => c.ForSource("latency").WhenAnomalouslyHigh(4, TimeSpan.FromMinutes(30)).Heal(p => p.With("shed", _ => { })))
            .AddCondition("feed-flapping", c => c.ForSource("feed").Occurrences(3, TimeSpan.FromMinutes(5)).Heal(p => p.With("renew", _ => { })))
            .AddCondition("disk-full", c => c.ForSource("disk").WhenValueAbove(90).Heal(p => p.With("prune", _ => { }))));

        var random = new Random(3);
        var at = host.Time.GetUtcNow();
        void Publish(int count)
        {
            for (var i = 0; i < count; i++)
            {
                at = at.AddMilliseconds(250);
                host.Signals.TryPublish(new Signal("queue", SignalSeverity.Healthy, at) { Value = 1_000 + (random.NextDouble() * 50) });
                host.Signals.TryPublish(new Signal("latency", SignalSeverity.Healthy, at) { Value = 20 + random.NextDouble() + (i % 50_000 == 0 ? 500 : 0) });
                host.Signals.TryPublish(new Signal("feed", i % 997 < 3 ? SignalSeverity.Unhealthy : SignalSeverity.Healthy, at));
                host.Signals.TryPublish(new Signal("disk", SignalSeverity.Healthy, at) { Value = i % 20_000 < 10 ? 95 : 50 });
                if (i % 1_000 == 0)
                {
                    // The test host also moves its clock on its own: never set it back.
                    if (at > host.Time.GetUtcNow())
                    {
                        host.Time.SetUtcNow(at);
                    }

                    Thread.Yield();
                }
            }
        }

        static long Retained()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(forceFullCollection: true);
        }

        // Fill every window, then publish ten times as much: what stays in memory must not follow.
        Publish(100_000);
        await Task.Delay(500);
        var before = Retained();
        Publish(1_000_000);
        await Task.Delay(500);
        var after = Retained();

        var growth = after - before;
        Assert.True(growth < 16 * 1024 * 1024, $"retained memory grew by {growth / 1024} KB over a million signals per source");
    }

    [Fact]
    public async Task The_http_handler_allocates_nothing_when_the_response_is_already_there()
    {
        var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK);
        var answered = Task.FromResult(response);
        using var bare = new System.Net.Http.HttpMessageInvoker(new Answered(answered), disposeHandler: true);
        using var measured = new System.Net.Http.HttpMessageInvoker(
            new HomeostatSignalHandler(new HttpClientWindow("forecast", new HttpClientSignalOptions()), TimeProvider.System) { InnerHandler = new Answered(answered) },
            disposeHandler: true);
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://forecast.test/");

        static async Task<long> Allocated(System.Net.Http.HttpMessageInvoker invoker, System.Net.Http.HttpRequestMessage request)
        {
            for (var i = 0; i < 1_000; i++)
            {
                await invoker.SendAsync(request, CancellationToken.None);   // warm-up
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
            {
                await invoker.SendAsync(request, CancellationToken.None);
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var extra = await Allocated(measured, request) - await Allocated(bare, request);
        Assert.True(extra < 10_000 * 8, $"the handler allocated {extra / 10_000.0} bytes per request");
    }

    private sealed class Answered(Task<System.Net.Http.HttpResponseMessage> response) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) => response;
    }

    private sealed class NullPublisher : ISignalPublisher
    {
        public bool TryPublish(Signal signal) => true;
    }

    // ---------------------------------------------------------------- memory bounds

    [Fact]
    public void Occurrences_keep_only_as_many_matches_as_the_count()
    {
        var builder = new ConditionBuilder("errors", new ServiceCollection());
        builder.ForSource("feed").Occurrences(3, TimeSpan.FromHours(1));
        var tracker = new ConditionTracker(builder.Build());

        for (var i = 0; i < 10_000; i++)
        {
            tracker.Observe(new Signal("feed", SignalSeverity.Unhealthy, T0.AddMilliseconds(i)));
        }

        Assert.Equal(ConditionStatus.Active, tracker.Snapshot().Status);
        var matches = MatchesOf(tracker.Definition);
        Assert.InRange(matches.Count, 0, 3);

        // Same results as before: still active within the window, over once the matches leave it.
        Assert.Equal(ConditionTransition.None, tracker.Observe(new Signal("feed", SignalSeverity.Healthy, T0.AddMinutes(30))));
        Assert.Equal(ConditionStatus.Active, tracker.Snapshot().Status);
        Assert.Equal(ConditionTransition.Cleared, tracker.Observe(new Signal("feed", SignalSeverity.Healthy, T0.AddHours(2))));
    }

    private static Queue<DateTimeOffset> MatchesOf(ConditionDefinition definition)
    {
        var target = definition.Record!.Target!;
        var field = target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(Queue<DateTimeOffset>));
        return (Queue<DateTimeOffset>)field.GetValue(target)!;
    }

    [Fact]
    public void A_window_stays_bounded_when_a_lagging_source_interleaves_past_timestamps()
    {
        var window = TimeSpan.FromMinutes(30);
        var series = new SignalSeries(window);
        var start = DateTimeOffset.Parse("2020-03-01T10:00:00Z");
        for (var i = 0; i < 40_000; i++)
        {
            var at = start.AddMilliseconds(10 * i);
            series.Add(new Signal("latency", SignalSeverity.Healthy, at) { Value = 1 });
            series.Add(new Signal("latency", SignalSeverity.Healthy, at.AddSeconds(-5)) { Value = 2 });   // a source 5 s behind
        }

        Assert.True(series.Count <= SignalSeries.HardLimit, $"{series.Count} points kept");
        Assert.True(series.Count <= SignalSeries.MaxPoints * 1.07, $"{series.Count} points kept");
        Assert.Equal(2, series.Latest);
    }
}
