using Homeostat.Healing;
using Homeostat.Notifications;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Homeostat.Tests;

public class CustomSinkTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_custom_sink_receives_the_selected_events()
    {
        var store = new IncidentStore();
        await using (var host = await HomeostatTestHost.StartAsync(
            h => h
                .AddCondition("feed-down", c => c
                    .ForSource("feed")
                    .Heal(p => p.With("renew", _ => { }).UseVerifier<EngineTests.AlwaysHealedVerifier>()))
                .AddEventSink<IncidentSink>()
                .AddEventSink<IncidentSink>(),
            services => services.AddSingleton(store)))
        {
            host.Publish("feed", SignalSeverity.Unhealthy);
            await host.WaitForRunAsync("feed-down");
        }

        var summary = Assert.Single(store.Summaries);
        Assert.Contains("Healed", summary);
    }

    internal sealed class IncidentStore
    {
        private readonly object _gate = new();
        private readonly List<string> _summaries = [];

        public IReadOnlyList<string> Summaries { get { lock (_gate) { return _summaries.ToArray(); } } }

        public Task AddAsync(string summary)
        {
            lock (_gate)
            {
                _summaries.Add(summary);
            }

            return Task.CompletedTask;
        }
    }

    internal sealed class IncidentSink(IncidentStore store) : IHomeostatEventSink
    {
        public IReadOnlyCollection<HomeostatEventKind>? Events => [HomeostatEventKind.RunCompleted];

        public Task WriteAsync(HomeostatEvent e, CancellationToken cancellationToken) => store.AddAsync(e.Summary);
    }

    [Fact]
    public void Events_dropped_from_a_full_sink_queue_are_counted_and_logged_at_most_once_a_minute()
    {
        var time = new FakeTimeProvider(T0);
        var logger = new CapturingLogger<EventSinkHost<SilentSink>>();
        var host = new EventSinkHost<SilentSink>(new SilentSink(), new EventSinkQueues(), Options.Create(new HomeostatOptions()), time, logger);
        HealingStepResult Step(int i) => new() { RunId = "r", ConditionName = "feed-down", Step = i, Name = "renew", Succeeded = true };

        // Not started: nothing reads the queue, so it fills up.
        for (var i = 0; i < EventSinkHost<SilentSink>.QueueSize + 5; i++)
        {
            host.OnStepCompleted(Step(i));
        }

        var first = Assert.Single(logger.Warnings);
        Assert.Contains("dropped 1 event", first);

        time.Advance(TimeSpan.FromSeconds(61));
        host.OnStepCompleted(Step(0));
        Assert.Equal(2, logger.Warnings.Count);
        Assert.Contains("dropped 5 event", logger.Warnings[1]);
    }

    internal sealed class SilentSink : IHomeostatEventSink
    {
        public Task WriteAsync(HomeostatEvent homeostatEvent, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];

        public List<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return [.. _warnings];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (_warnings)
                {
                    _warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}
