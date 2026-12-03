using Homeostat.Healing;
using Homeostat.Persistence;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Homeostat.Tests;

/// <summary>
/// The Homeostat health check: how it is registered, the status it reports, and what it says when the store fails or
/// does not answer.
/// </summary>
public class HealthCheckTests
{
    [Fact]
    public void The_Homeostat_check_registration_takes_a_timeout_and_keeps_Degraded_as_its_own_failure_status()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddHomeostatCheck(failureStatus: HealthStatus.Unhealthy, tags: ["ready"], timeout: TimeSpan.FromSeconds(2));
        using var provider = services.BuildServiceProvider();

        var registration = Assert.Single(provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations);
        Assert.Equal("homeostat", registration.Name);
        Assert.Equal(TimeSpan.FromSeconds(2), registration.Timeout);
        Assert.Equal(HealthStatus.Degraded, registration.FailureStatus);   // a check that throws or times out: decision I6
        Assert.Contains("ready", registration.Tags);
    }

    [Theory]
    [InlineData(null, HealthStatus.Degraded)]
    [InlineData(HealthStatus.Unhealthy, HealthStatus.Unhealthy)]
    public async Task The_failure_status_is_reported_when_Homeostat_needs_attention_and_null_means_Degraded(HealthStatus? failureStatus, HealthStatus expected)
    {
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition("feed-down", c => c.ForSource("feed")),
            configureServices: services => services.AddHealthChecks().AddHomeostatCheck(failureStatus: failureStatus));

        host.Control.Pause();
        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(expected, report.Entries["homeostat"].Status);
    }

    [Fact]
    public async Task A_Homeostat_check_that_times_out_is_degraded_even_with_an_unhealthy_failure_status()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FaultyStore().Hang(nameof(IHomeostatStore.GetBudgetUsedAsync), release.Task);
        try
        {
            await using var host = await HomeostatTestHost.StartAsync(
                h => h.UseStore(_ => store),
                configureServices: services => services.AddHealthChecks()
                    .AddHomeostatCheck(failureStatus: HealthStatus.Unhealthy, timeout: TimeSpan.FromMilliseconds(100)));

            var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

            Assert.Equal(HealthStatus.Degraded, report.Entries["homeostat"].Status);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_store_outage_is_reported_as_degraded_even_with_an_unhealthy_failure_status()
    {
        var store = new ScriptedControlStore { Fail = new InvalidOperationException("store down") };
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.UseStore(_ => store),
            services => services.AddHealthChecks().AddHomeostatCheck(failureStatus: HealthStatus.Unhealthy));

        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Degraded, report.Entries["homeostat"].Status);
        Assert.Equal("The Homeostat store is unavailable.", report.Entries["homeostat"].Description);
    }

    [Fact]
    public async Task The_health_check_logs_the_store_error_and_does_not_return_it()
    {
        var logs = new CollectingLoggerProvider();
        var store = new FaultyStore { SupportsConditionHistory = true, SupportsDocuments = true }
            .Fail(nameof(IHomeostatStore.GetBudgetUsedAsync), () => new InvalidOperationException("connection refused by redis-01.internal:6379"));
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.UseStore(_ => store),
            services => services
                .AddLogging(b => b.AddProvider(logs))
                .AddHealthChecks().AddHomeostatCheck());
        var checks = host.Services.GetRequiredService<HealthCheckService>();

        var entry = (await checks.CheckHealthAsync()).Entries["homeostat"];
        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("The Homeostat store is unavailable.", entry.Description);
        Assert.Null(entry.Exception);
        lock (logs.Entries)
        {
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Exception?.Message.Contains("redis-01", StringComparison.Ordinal) == true);
        }

        // A second failure within the minute is logged at Debug only.
        entry = (await checks.CheckHealthAsync()).Entries["homeostat"];
        Assert.Null(entry.Exception);
        lock (logs.Entries)
        {
            Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("health check", StringComparison.Ordinal));
        }
    }

    // ---------------------------------------------------------------- helpers

    private sealed class CollectingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Category, string Message, Exception? Exception)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CollectingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries)
                {
                    owner.Entries.Add((logLevel, category, formatter(state, exception), exception));
                }
            }
        }
    }
}
