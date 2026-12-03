using System.Net;
using Homeostat.Conditions;
using Homeostat.Polly;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.CircuitBreaker;
using Polly.Registry;

namespace Homeostat.Tests;

public class PollyAndTestingTests
{
    [Theory]
    [InlineData(CircuitState.Closed, SignalSeverity.Healthy)]
    [InlineData(CircuitState.HalfOpen, SignalSeverity.Degraded)]
    [InlineData(CircuitState.Open, SignalSeverity.Unhealthy)]
    [InlineData(CircuitState.Isolated, SignalSeverity.Unhealthy)]
    public void Circuit_states_map_to_severities(CircuitState state, SignalSeverity expected)
        => Assert.Equal(expected, CircuitBreakerSignalDetector.Map(state));

    [Fact]
    public void Tracking_requires_circuit_breaker_signals_to_be_enabled()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.TrackCircuitBreaker("forecast-circuit"));
    }

    [Fact]
    public void Tracking_returns_a_new_provider_each_time()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHomeostat().AddCircuitBreakerSignals();
        using var provider = services.BuildServiceProvider();

        var first = provider.TrackCircuitBreaker("forecast-circuit");
        var second = provider.TrackCircuitBreaker("forecast-circuit");

        Assert.NotSame(first, second);
    }

    [Fact]
    public void HealingContextFactory_creates_a_usable_context()
    {
        var context = HealingContextFactory.Create(conditionName: "feed-down", stepName: "renew");

        Assert.Equal("feed-down", context.ConditionName);
        Assert.Equal("renew", context.StepName);
        Assert.Equal(ConditionStatus.Active, context.GetConditionState().Status);
        Assert.NotNull(context.Services);
    }

    [Fact]
    public async Task FaultInjectingHandler_returns_the_configured_status_while_active()
    {
        var fault = new FaultSwitch();
        using var client = new HttpClient(new FaultInjectingHandler(fault, HttpStatusCode.BadGateway) { InnerHandler = new OkHandler() });

        using (var ok = await client.GetAsync("http://dependency.test/"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        fault.Activate();
        using var failed = await client.GetAsync("http://dependency.test/");
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
    }

    [Fact]
    public async Task A_circuit_breaker_source_reports_the_worst_state_of_its_pipelines_and_drops_disposed_ones()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHomeostat().AddCircuitBreakerSignals();
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<CircuitBreakerRegistry>();

        var control = new CircuitBreakerManualControl();
        await using var pipelines = new ResiliencePipelineRegistry<string>();
        foreach (var authority in new[] { "radar-a", "radar-b" })
        {
            pipelines.TryAddBuilder(authority, (pipeline, _) => pipeline.AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                StateProvider = provider.TrackCircuitBreaker("radar-circuit"),
                ManualControl = authority == "radar-a" ? control : null,
            }));
            _ = pipelines.GetPipeline(authority);
        }

        Assert.Equal([("radar-circuit", CircuitState.Closed)], registry.States().ToArray());
        await control.IsolateAsync();
        Assert.Equal([("radar-circuit", CircuitState.Isolated)], registry.States().ToArray());   // one of two is enough

        await pipelines.DisposeAsync();
        Assert.Empty(registry.States());
        Assert.Equal(0, registry.Count("radar-circuit"));

        // Pipelines rebuilt without being disposed cannot grow the list without bound.
        for (var i = 0; i < CircuitBreakerRegistry.MaxProvidersPerSource + 10; i++)
        {
            provider.TrackCircuitBreaker("forecast-circuit");
        }

        Assert.Equal(CircuitBreakerRegistry.MaxProvidersPerSource, registry.Count("forecast-circuit"));
    }

    [Fact]
    public async Task The_test_host_publishes_a_value_and_takes_its_services_as_configureServices()
    {
        await using var host = await HomeostatTestHost.StartAsync(
            h => h.AddCondition("queue-long", c => c.ForSource("queue").WhenValueAbove(100)),
            configureServices: services => services.AddSingleton(new Marker()));

        Assert.NotNull(host.Services.GetService<Marker>());
        Assert.True(host.Publish("queue", SignalSeverity.Healthy, value: 150));
        await host.WaitForConditionAsync("queue-long", Conditions.ConditionStatus.Active);
        Assert.Equal(150, host.Control.GetConditions().Single().LastSignal!.Value);
    }

    private sealed class Marker;

    [Fact]
    public async Task Disposing_the_test_host_twice_does_nothing_the_second_time()
    {
        var host = await HomeostatTestHost.StartAsync(h => h.AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }))));

        await host.DisposeAsync();
        await host.DisposeAsync();
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
    }
}
