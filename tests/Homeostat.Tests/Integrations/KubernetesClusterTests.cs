using Homeostat.Healing;
using Homeostat.Kubernetes;
using Homeostat.Signals;
using Homeostat.Testing;

namespace Homeostat.Tests;

/// <summary>
/// The Kubernetes actions against a real cluster, with the service account and the Role of docs/cloud.md. Skipped
/// unless HOMEOSTAT_TEST_KUBERNETES_SERVER is set: the CI "kubernetes" job sets it up on a kind cluster (see
/// .github/workflows/ci.yml), with a deployment "weather-api" whose pod may be evicted, a deployment
/// "weather-protected" whose only pod a PodDisruptionBudget protects, and a deployment "weather-release" with two versions.
/// </summary>
public class KubernetesClusterTests
{
    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"No Kubernetes cluster: set {name} (see the kubernetes job of the CI workflow).");
        return value!.Trim();
    }

    private static Task<HomeostatTestHost> StartAsync(string pod, Action<HealingPlanBuilder> plan)
        => HomeostatTestHost.StartAsync(h => h
            .Configure(o => o.DefaultActionTimeout = TimeSpan.FromDays(1))   // real calls, simulated time
            .UseKubernetes(o =>
            {
                o.ApiServer = new Uri(Variable("HOMEOSTAT_TEST_KUBERNETES_SERVER"));
                o.CertificateAuthorityPath = Variable("HOMEOSTAT_TEST_KUBERNETES_CA");
                o.TokenPath = Variable("HOMEOSTAT_TEST_KUBERNETES_TOKEN");
                o.Namespace = Variable("HOMEOSTAT_TEST_KUBERNETES_NAMESPACE");
                o.PodName = pod;
                o.NodeName = "unused";
            })
            .AddCondition("weather-api-sick", c => c.ForSource("weather-api").Heal(p => plan(p.UseVerifier<CachingTests.NeverHealed>()))));

    private static readonly RestartLimits Limits = new(TimeSpan.Zero, 3, TimeSpan.FromHours(1));

    [Fact]
    public async Task A_pod_is_evicted_and_the_deployment_restarted_and_scaled_with_the_documented_role()
    {
        // The eviction first: the rollout restart replaces the pod.
        await using var host = await StartAsync(Variable("HOMEOSTAT_TEST_KUBERNETES_POD"), p => p
            .RestartPod(gracePeriod: TimeSpan.FromSeconds(1), requireApproval: false, limits: Limits)
            .RolloutRestart("weather-api", requireApproval: false)
            .ScaleDeployment("weather-api", by: 1, maximum: 2, requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick", TimeSpan.FromMinutes(1));

        Assert.All(run.Steps, s => Assert.True(s.Succeeded, s.Error?.ToString()));
    }

    [Fact]
    public async Task A_deployment_is_rolled_back_once_and_never_rolled_forward()
    {
        // weather-release has two versions (the CI job sets an environment variable after creating it). The test host's
        // clock starts in 2030, years after the cluster's ReplicaSets were created: the window covers that.
        var within = TimeSpan.FromDays(3650);
        await using (var host = await StartAsync("unused", p => p.RollbackDeployment("weather-release", within, requireApproval: false)))
        {
            host.Publish("weather-api", SignalSeverity.Unhealthy);
            var run = await host.WaitForRunAsync("weather-api-sick", TimeSpan.FromMinutes(1));
            Assert.True(run.Steps.Single().Succeeded, run.Steps.Single().Error?.ToString());
        }

        // Back on the first version, the previous one is newer: a second rollback would bring the removed version back.
        await using (var host = await StartAsync("unused", p => p.RollbackDeployment("weather-release", within, requireApproval: false)))
        {
            host.Publish("weather-api", SignalSeverity.Unhealthy);
            var run = await host.WaitForRunAsync("weather-api-sick", TimeSpan.FromMinutes(1));
            Assert.Contains("already been rolled back", run.Steps.Single().Error!.Message);
        }
    }

    [Fact]
    public async Task A_pod_protected_by_a_disruption_budget_is_not_evicted()
    {
        await using var host = await StartAsync(Variable("HOMEOSTAT_TEST_KUBERNETES_PROTECTED_POD"), p => p
            .RestartPod(requireApproval: false, limits: Limits));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick", TimeSpan.FromMinutes(1));

        var error = Assert.IsType<InvalidOperationException>(Assert.Single(run.Steps).Error);
        Assert.Contains("PodDisruptionBudget", error.Message);
    }
}
