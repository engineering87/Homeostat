using Homeostat.Detectors;
using Homeostat.Healing;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Homeostat.Tests;

public class DetectorTests
{
    [Fact]
    public async Task ThreadPool_detector_publishes_a_signal_with_latency()
    {
        var sink = new CollectingPublisher();
        var detector = new ThreadPoolStarvationDetector(Options.Create(new ThreadPoolStarvationDetectorOptions()), TimeProvider.System);

        await detector.DetectAsync(sink, CancellationToken.None);

        var signal = Assert.Single(sink.Signals);
        Assert.Equal("threadpool", signal.Source);
        Assert.True(signal.Tags!.ContainsKey("latency_ms"));
    }

    [Fact]
    public async Task Memory_detector_publishes_a_signal_after_a_collection()
    {
        GC.Collect();
        var sink = new CollectingPublisher();
        var detector = new MemoryPressureDetector(Options.Create(new MemoryPressureDetectorOptions()), TimeProvider.System);

        await detector.DetectAsync(sink, CancellationToken.None);

        var signal = Assert.Single(sink.Signals);
        Assert.Equal("memory", signal.Source);
        Assert.True(signal.Tags!.ContainsKey("load"));
    }

    [Fact]
    public async Task Exception_rate_detector_reports_the_rate_since_the_previous_sample()
    {
        var time = new FakeTimeProvider();
        var options = new ExceptionRateDetectorOptions { DegradedPerSecond = 1, UnhealthyPerSecond = 1_000_000 };
        using var detector = new ExceptionRateDetector(Options.Create(options), time);
        var sink = new CollectingPublisher();

        for (var i = 0; i < 5; i++)
        {
            try
            {
                throw new InvalidOperationException("Test exception.");
            }
            catch (InvalidOperationException)
            {
                // Counted by the detector.
            }
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await detector.DetectAsync(sink, CancellationToken.None);

        // Other tests running in parallel can only add exceptions, never remove them.
        Assert.Equal(SignalSeverity.Degraded, Assert.Single(sink.Signals).Severity);
    }

    [Fact]
    public async Task Custom_detectors_feed_conditions()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .AddDetector<AlwaysUnhealthyDetector>()
            .AddCondition("custom-down", c => c
                .ForSource("custom")
                .Heal(p => p.With("noop", _ => { }).UseVerifier<EngineTests.AlwaysHealedVerifier>())));

        var run = await host.WaitForRunAsync("custom-down");

        Assert.Equal(HealingRunOutcome.Healed, run.Outcome);
    }

    [Fact]
    public void The_thread_pool_detector_options_are_named_after_their_method()
    {
        var parameter = typeof(HomeostatBuilder).GetMethod(nameof(HomeostatBuilder.AddThreadPoolStarvationDetector))!.GetParameters()[0];
        Assert.Equal(typeof(Action<ThreadPoolStarvationDetectorOptions>), parameter.ParameterType);
    }

    [Fact]
    public async Task Detector_options_are_validated_at_startup()
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => HomeostatTestHost.StartAsync(h => h
            .AddThreadPoolStarvationDetector(o => o.UnhealthyLatency = TimeSpan.FromMilliseconds(-1))));
        Assert.Contains("ThreadPoolStarvationDetectorOptions", error.Message);
    }

    [Fact]
    public async Task A_slow_detector_does_not_delay_the_others()
    {
        await using var host = await HomeostatTestHost.StartAsync(h => h
            .Configure(o => o.DetectionInterval = TimeSpan.FromSeconds(1))
            .AddDetector<SlowDetector>()
            .AddDetector<QuickDetector>()
            .AddCondition("custom-down", c => c.ForSource("custom")));

        try
        {
            // Before, the quick detector waited for the slow one (up to 30 s of real time) at every interval.
            await PollyControlTests.WaitUntilAsync(() => SlowDetector.Calls == 1 && QuickDetector.Calls >= 3);
            Assert.Equal(1, SlowDetector.Calls);
        }
        finally
        {
            SlowDetector.Release.TrySetResult();
        }
    }

    internal sealed class SlowDetector : ISignalDetector
    {
        private static int s_calls;   // created by the container: counted here (only one test uses it)

        public static TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static int Calls => Volatile.Read(ref s_calls);

        public ValueTask DetectAsync(ISignalPublisher signals, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref s_calls);
            return new ValueTask(Release.Task);   // ignores its token
        }
    }

    internal sealed class QuickDetector : ISignalDetector
    {
        private static int s_calls;

        public static int Calls => Volatile.Read(ref s_calls);

        public ValueTask DetectAsync(ISignalPublisher signals, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref s_calls);
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class AlwaysUnhealthyDetector : ISignalDetector
    {
        public ValueTask DetectAsync(ISignalPublisher signals, CancellationToken cancellationToken)
        {
            signals.TryPublish("custom", SignalSeverity.Unhealthy);
            return ValueTask.CompletedTask;
        }
    }
}
