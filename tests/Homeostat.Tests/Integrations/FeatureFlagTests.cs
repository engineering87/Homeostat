using Homeostat.FeatureManagement;
using Homeostat.OpenFeature;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FeatureManagement;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Model;

namespace Homeostat.Tests;

public class FeatureFlagTests
{
    private static ServiceProvider FeatureServices()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureManagement:ForecastMaps:EnabledFor:0:Name"] = "Homeostat.Switch",
            ["FeatureManagement:ForecastMaps:EnabledFor:0:Parameters:Switch"] = "shed-forecast-maps",
            ["FeatureManagement:DegradedBanner:EnabledFor:0:Name"] = "Homeostat.Switch",
            ["FeatureManagement:DegradedBanner:EnabledFor:0:Parameters:Switch"] = "shed-forecast-maps",
            ["FeatureManagement:DegradedBanner:EnabledFor:0:Parameters:EnabledWhen"] = "On",
            ["FeatureManagement:Broken:EnabledFor:0:Name"] = "Homeostat.Switch",
        }).Build();

        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHomeostat();
        services.AddFeatureManagement().AddHomeostatSwitchFilter();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Feature_filter_follows_the_switch()
    {
        await using var services = FeatureServices();
        var features = services.GetRequiredService<IFeatureManager>();
        var switches = services.GetRequiredService<IHomeostatSwitches>();

        Assert.True(await features.IsEnabledAsync("ForecastMaps"));
        Assert.False(await features.IsEnabledAsync("DegradedBanner"));

        switches.TurnOn("shed-forecast-maps");
        Assert.False(await features.IsEnabledAsync("ForecastMaps"));
        Assert.True(await features.IsEnabledAsync("DegradedBanner"));

        switches.TurnOff("shed-forecast-maps");
        Assert.True(await features.IsEnabledAsync("ForecastMaps"));
    }

    [Fact]
    public async Task Feature_filter_without_a_switch_name_never_fails_the_feature_check()
    {
        await using var services = FeatureServices();
        var features = services.GetRequiredService<IFeatureManager>();

        // A configuration typo must not fail every request that checks the feature: it is logged, and the feature is
        // enabled, as when the switch is off.
        Assert.True(await features.IsEnabledAsync("Broken"));
    }

    [Fact]
    public async Task OpenFeature_provider_resolves_switches_as_boolean_flags()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHomeostat();
        await using var provider = services.BuildServiceProvider();
        var switches = provider.GetRequiredService<IHomeostatSwitches>();
        var flags = new HomeostatSwitchProvider(switches, "homeostat.");

        var off = await flags.ResolveBooleanValueAsync("homeostat.serve-cached-forecast", true);
        Assert.False(off.Value);
        Assert.Equal("off", off.Variant);

        switches.TurnOn("serve-cached-forecast");
        var on = await flags.ResolveBooleanValueAsync("homeostat.serve-cached-forecast", false);
        Assert.True(on.Value);
        Assert.Equal(Reason.Static, on.Reason);

        var unknown = await flags.ResolveBooleanValueAsync("serve-cached-forecast", false);
        Assert.Equal(ErrorType.FlagNotFound, unknown.ErrorType);
        Assert.False(unknown.Value);

        var text = await flags.ResolveStringValueAsync("homeostat.serve-cached-forecast", "fallback");
        Assert.Equal(ErrorType.TypeMismatch, text.ErrorType);
        Assert.Equal("fallback", text.Value);

        // Not ours: a multi-provider moves on to the next provider.
        var other = await flags.ResolveStringValueAsync("forecast-units", "metric");
        Assert.Equal(ErrorType.FlagNotFound, other.ErrorType);
    }

    [Fact]
    public async Task OpenFeature_client_sees_switches_and_change_events()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHomeostat();
        await using var provider = services.BuildServiceProvider();
        var switches = provider.GetRequiredService<IHomeostatSwitches>();
        var domain = $"homeostat-{Guid.NewGuid():N}";

        var changed = new TaskCompletionSource<ProviderEventPayload?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Api.Instance.SetProviderAsync(domain, new HomeostatSwitchProvider(switches));
        var client = Api.Instance.GetClient(domain);
        client.AddHandler(ProviderEventTypes.ProviderConfigurationChanged, payload => changed.TrySetResult(payload));

        Assert.False(await client.GetBooleanValueAsync("shed-forecast-maps", false));
        switches.TurnOn("shed-forecast-maps");
        Assert.True(await client.GetBooleanValueAsync("shed-forecast-maps", false));

        var payload = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["shed-forecast-maps"], payload!.FlagsChanged!);
    }

    [Fact]
    public async Task OpenFeature_change_events_announce_every_switch_turned_on_back_to_back()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHomeostat();
        await using var provider = services.BuildServiceProvider();
        var switches = provider.GetRequiredService<IHomeostatSwitches>();
        var domain = $"homeostat-{Guid.NewGuid():N}";

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Api.Instance.SetProviderAsync(domain, new HomeostatSwitchProvider(switches));
        var client = Api.Instance.GetClient(domain);
        client.AddHandler(ProviderEventTypes.ProviderConfigurationChanged, payload =>
        {
            lock (seen)
            {
                seen.UnionWith(payload?.FlagsChanged ?? []);
                if (seen.Contains("shed-forecast-maps") && seen.Contains("serve-cached-forecast"))
                {
                    both.TrySetResult();
                }
            }
        });

        // Back to back: the SDK's event channel holds one event, so the second change arrives while the first is unread.
        switches.TurnOn("shed-forecast-maps");
        switches.TurnOn("serve-cached-forecast");

        await both.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task OpenFeature_provider_initialized_again_after_a_shutdown_announces_changes()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHomeostat();
        await using var provider = services.BuildServiceProvider();
        var switches = provider.GetRequiredService<IHomeostatSwitches>();
        var homeostat = new HomeostatSwitchProvider(switches);

        await homeostat.InitializeAsync(EvaluationContext.Empty);
        switches.TurnOn("shed-forecast-maps");
        switches.TurnOn("serve-cached-forecast");   // the pump waits: nothing reads the channel yet
        await homeostat.ShutdownAsync();
        await homeostat.InitializeAsync(EvaluationContext.Empty);

        var reader = homeostat.GetEventChannel().Reader;
        var first = (ProviderEventPayload)await reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["shed-forecast-maps"], first.FlagsChanged!);

        // A change after the restart is announced, even if it arrived while the stopped pump was still winding down.
        switches.TurnOn("reports-read-only");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var announced = new List<string>();
        while (!announced.Contains("reports-read-only") && DateTime.UtcNow < deadline)
        {
            var next = (ProviderEventPayload)await reader.ReadAsync().AsTask().WaitAsync(deadline - DateTime.UtcNow);
            announced.AddRange(next.FlagsChanged ?? []);
        }

        Assert.Contains("reports-read-only", announced);
        await homeostat.ShutdownAsync();
    }

    private sealed class CollectingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Invalid_switch_filter_parameters_are_warned_about_once_per_feature()
    {
        var logger = new CollectingLogger<HomeostatSwitchFilter>();
        var services = new ServiceCollection().AddLogging();
        services.AddHomeostat();
        await using var provider = services.BuildServiceProvider();
        var filter = new HomeostatSwitchFilter(provider.GetRequiredService<IHomeostatSwitches>(), logger);
        var missing = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var wrong = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Switch"] = "s", ["EnabledWhen"] = "Sometimes" }).Build();

        foreach (var (feature, parameters) in new[] { ("ForecastMaps", missing), ("ForecastMaps", missing), ("RadarLoop", wrong), ("RadarLoop", wrong) })
        {
            Assert.True(await filter.EvaluateAsync(new Microsoft.FeatureManagement.FeatureFilterEvaluationContext { FeatureName = feature, Parameters = parameters }));
        }

        Assert.Equal(2, logger.Messages.Count);
        Assert.Contains(logger.Messages, m => m.Contains("ForecastMaps", StringComparison.Ordinal) && m.Contains("'Switch'", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, m => m.Contains("RadarLoop", StringComparison.Ordinal) && m.Contains("Sometimes", StringComparison.Ordinal));
    }
}
