using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homeostat.Healing;
using Homeostat.Kubernetes;
using Homeostat.Signals;
using Homeostat.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

public sealed class KubernetesTests : IAsyncDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("homeostat-k8s-").FullName;
    private readonly List<(string Method, string Path, string? ContentType, string? Authorization, string Body)> _requests = [];
    private WebApplication? _server;
    private int _scaleConflicts;
    private string _deployment = "{}";
    private string _replicaSets = """{"items":[]}""";
    private HttpStatusCode? _rollbackStatus;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>A fake API server over HTTPS, with a certificate signed by a CA generated for the test.</summary>
    private async Task<(Uri Server, string CaPath)> StartApiServerAsync(
        HttpStatusCode status = HttpStatusCode.OK, int replicas = 2, bool podHasController = true, bool nodeCordoned = false, string serverName = "localhost")
    {
        var (ca, server) = Certificates(serverName);
        var caPath = Path.Combine(_directory, "ca.crt");
        await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem());
        await File.WriteAllTextAsync(Path.Combine(_directory, "token"), "sa-token-1\n");

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(server)));
        var app = builder.Build();
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            lock (_requests)
            {
                _requests.Add((context.Request.Method, context.Request.Path.ToUriComponent(), context.Request.ContentType,
                    context.Request.Headers.Authorization.ToString(), body));
            }

            var conflict = context.Request.Method == "PATCH" && context.Request.Path.Value!.EndsWith("/scale", StringComparison.Ordinal)
                && Interlocked.Decrement(ref _scaleConflicts) >= 0;
            if (conflict)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                await context.Response.WriteAsync("""{"kind":"Status","message":"the object has been modified","reason":"Conflict","code":409}""");
                return;
            }

            if (_rollbackStatus is { } refused && context.Request.ContentType == "application/json-patch+json")
            {
                context.Response.StatusCode = (int)refused;
                await context.Response.WriteAsync("""{"kind":"Status","message":"the server rejected our request due to an error in our request","code":422}""");
                return;
            }

            context.Response.StatusCode = (int)status;
            context.Response.ContentType = "application/json";
            var path = context.Request.Path.Value!;
            var get = context.Request.Method == "GET";
            await context.Response.WriteAsync(status != HttpStatusCode.OK
                ? """{"kind":"Status","message":"deployments.apps \"weather-api\" is forbidden","reason":"Forbidden","code":403}"""
                : get && path.EndsWith("/deployments/weather-api", StringComparison.Ordinal) ? _deployment
                : get && path.EndsWith("/replicasets", StringComparison.Ordinal) ? _replicaSets
                : get && path.EndsWith("/scale", StringComparison.Ordinal) ? $$$"""{"metadata":{"resourceVersion":"42"},"spec":{"replicas":{{{replicas}}}}}"""
                : get && path.Contains("/pods/", StringComparison.Ordinal) ? (podHasController
                    ? """{"metadata":{"name":"weather-api-7d9","ownerReferences":[{"kind":"ReplicaSet","name":"weather-api-5f","controller":true}]}}"""
                    : """{"metadata":{"name":"weather-api-7d9"}}""")
                : get && path.StartsWith("/api/v1/nodes/", StringComparison.Ordinal) ? $$$"""{"spec":{"unschedulable":{{{(nodeCordoned ? "true" : "false")}}}}}"""
                : "{}");
        });
        await app.StartAsync();
        _server = app;
        var port = new Uri(app.Urls.First()).Port;
        return (new Uri($"https://localhost:{port}"), caPath);
    }

    private Task<HomeostatTestHost> StartHostAsync(Uri server, string caPath, Action<HealingPlanBuilder> plan)
        => HomeostatTestHost.StartAsync(h => h
            // Real HTTPS calls inside the actions: simulated time races ahead of them, so their timeout is long.
            .Configure(o => o.DefaultActionTimeout = TimeSpan.FromDays(1))
            .UseKubernetes(o =>
            {
                o.ApiServer = server;
                o.CertificateAuthorityPath = caPath;
                o.TokenPath = Path.Combine(_directory, "token");
                o.Namespace = "weather";
                o.PodName = "weather-api-7d9";
                o.NodeName = "node-1";
            })
            .AddCondition("weather-api-sick", c => c.ForSource("weather-api").Heal(p => plan(p.UseVerifier<CachingTests.NeverHealed>()))));

    [Fact]
    public async Task Actions_call_the_api_server_with_the_service_account_token()
    {
        var (server, caPath) = await StartApiServerAsync();
        await using var host = await StartHostAsync(server, caPath, p => p
            .RolloutRestart("weather-api", requireApproval: false)
            .ScaleDeployment("weather-api", by: 2, maximum: 3, requireApproval: false)
            .CordonNode(requireApproval: false)
            .RestartPod(gracePeriod: TimeSpan.FromSeconds(15), requireApproval: false, limits: new RestartLimits(TimeSpan.Zero, 3, TimeSpan.FromHours(1))));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.All(run.Steps, s => Assert.True(s.Succeeded, s.Error?.ToString()));
        var requests = _requests.ToArray();
        Assert.All(requests, r => Assert.Equal("Bearer sa-token-1", r.Authorization));

        Assert.Equal(("PATCH", "/apis/apps/v1/namespaces/weather/deployments/weather-api", "application/strategic-merge-patch+json"),
            (requests[0].Method, requests[0].Path, requests[0].ContentType));
        Assert.True(JsonDocument.Parse(requests[0].Body).RootElement.GetProperty("spec").GetProperty("template")
            .GetProperty("metadata").GetProperty("annotations").TryGetProperty("kubectl.kubernetes.io/restartedAt", out _));

        Assert.Equal(("GET", "/apis/apps/v1/namespaces/weather/deployments/weather-api/scale"), (requests[1].Method, requests[1].Path));
        Assert.Equal(("PATCH", "application/merge-patch+json"), (requests[2].Method, requests[2].ContentType));
        var scale = JsonDocument.Parse(requests[2].Body).RootElement;
        Assert.Equal(3, scale.GetProperty("spec").GetProperty("replicas").GetInt32());                  // 2 + 2, capped at 3
        Assert.Equal("42", scale.GetProperty("metadata").GetProperty("resourceVersion").GetString());   // conditional update

        Assert.Equal(("GET", "/api/v1/nodes/node-1"), (requests[3].Method, requests[3].Path));
        Assert.Equal(("PATCH", "/api/v1/nodes/node-1"), (requests[4].Method, requests[4].Path));
        Assert.True(JsonDocument.Parse(requests[4].Body).RootElement.GetProperty("spec").GetProperty("unschedulable").GetBoolean());

        Assert.Equal(("GET", "/api/v1/namespaces/weather/pods/weather-api-7d9"), (requests[5].Method, requests[5].Path));
        Assert.Equal(("POST", "/api/v1/namespaces/weather/pods/weather-api-7d9/eviction"), (requests[6].Method, requests[6].Path));
        var eviction = JsonDocument.Parse(requests[6].Body).RootElement;
        Assert.Equal("Eviction", eviction.GetProperty("kind").GetString());
        Assert.Equal(15, eviction.GetProperty("deleteOptions").GetProperty("gracePeriodSeconds").GetInt32());
    }

    [Fact]
    public async Task Kubernetes_actions_require_approval_by_default()
    {
        var (server, caPath) = await StartApiServerAsync();
        await using var host = await StartHostAsync(server, caPath, p => p.RestartPod());

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        await PollyControlTests.WaitUntilAsync(() => host.Approvals.GetPending().Count == 1);

        Assert.Empty(_requests);
    }

    [Fact]
    public async Task An_api_server_signed_by_another_authority_is_not_trusted()
    {
        var (server, _) = await StartApiServerAsync();
        var (otherCa, _) = Certificates();
        var otherPath = Path.Combine(_directory, "other-ca.crt");
        await File.WriteAllTextAsync(otherPath, otherCa.ExportCertificatePem());
        await using var host = await StartHostAsync(server, otherPath, p => p.RolloutRestart("weather-api", requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.False(run.Steps.Single().Succeeded);
        Assert.IsType<HttpRequestException>(run.Steps.Single().Error);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Forbidden_answers_explain_the_missing_permission()
    {
        var (server, caPath) = await StartApiServerAsync(HttpStatusCode.Forbidden);
        await using var host = await StartHostAsync(server, caPath, p => p.RolloutRestart("weather-api", requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        var error = Assert.IsType<KubernetesApiException>(run.Steps.Single().Error);
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Contains("is forbidden", error.Message);
        Assert.Contains("Role", error.Message);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../../nodes/node-1")]
    [InlineData("Weather-API")]
    [InlineData("weather-api\n")]
    public void Names_that_could_change_the_request_target_are_refused(string name)
    {
        new ServiceCollection().AddHomeostat(h => h.AddCondition("x", c => c.ForSource("x").Heal(p =>
        {
            Assert.Throws<ArgumentException>(() => p.RolloutRestart(name));
            Assert.Throws<ArgumentException>(() => p.ScaleDeployment(name, by: 1, maximum: 3));
            Assert.Throws<ArgumentException>(() => p.RollbackDeployment(name));
            p.With("ok", _ => { });
        })));
    }

    [Fact]
    public async Task Scaling_reads_again_when_the_deployment_changed_meanwhile()
    {
        _scaleConflicts = 2;   // a rollout in progress: two conditional updates in a row lose the race
        var (server, caPath) = await StartApiServerAsync();
        await using var host = await StartHostAsync(server, caPath, p => p.ScaleDeployment("weather-api", by: 1, maximum: 3, requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.True(run.Steps.Single().Succeeded, run.Steps.Single().Error?.ToString());
        Assert.Equal(["GET", "PATCH", "GET", "PATCH", "GET", "PATCH"], _requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Scaling_never_goes_the_other_way()
    {
        var (server, caPath) = await StartApiServerAsync(replicas: 12);
        await using var host = await StartHostAsync(server, caPath, p => p.ScaleDeployment("weather-api", by: 2, maximum: 10, requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.Contains("cannot scale it out", run.Steps.Single().Error!.Message);
        Assert.Equal("GET", _requests.Single().Method);        // 12 replicas stay 12
    }

    [Fact]
    public async Task A_pod_without_a_controller_and_an_already_cordoned_node_are_left_alone()
    {
        var (server, caPath) = await StartApiServerAsync(podHasController: false, nodeCordoned: true);
        await using var host = await StartHostAsync(server, caPath, p => p
            .CordonNode(requireApproval: false)
            .RestartPod(requireApproval: false, limits: new RestartLimits(TimeSpan.Zero, 3, TimeSpan.FromHours(1))));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.Contains("already cordoned", run.Steps[0].Error!.Message);
        Assert.Contains("no controller", run.Steps[1].Error!.Message);
        Assert.All(_requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task A_server_certificate_for_another_name_is_not_trusted_even_from_the_cluster_authority()
    {
        var (server, caPath) = await StartApiServerAsync(serverName: "kubernetes.other.example");
        await using var host = await StartHostAsync(server, caPath, p => p.RolloutRestart("weather-api", requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.IsType<HttpRequestException>(run.Steps.Single().Error);
        Assert.Empty(_requests);
    }

    // The test host's clock starts at 2030-01-01T00:00Z, and runs ahead of real calls: the windows below are wide.
    private static readonly TimeSpan ReleasedWithin = TimeSpan.FromDays(2);

    private static JsonObject Template(string image, int? hash = null, string? restartedAt = null)
    {
        var labels = new JsonObject { ["app"] = "weather-api" };
        if (hash is not null)
        {
            labels["pod-template-hash"] = $"h{hash}";
        }

        var metadata = new JsonObject { ["creationTimestamp"] = null, ["labels"] = labels };
        if (restartedAt is not null)
        {
            metadata["annotations"] = new JsonObject { ["kubectl.kubernetes.io/restartedAt"] = restartedAt };
        }

        return new JsonObject
        {
            ["metadata"] = metadata,
            ["spec"] = new JsonObject { ["containers"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "api", ["image"] = image }) },
        };
    }

    private static JsonObject ReplicaSet(int revision, string createdAt, string image, string? restartedAt = null, string owner = "uid-weather-api") => new()
    {
        ["metadata"] = new JsonObject
        {
            ["name"] = $"weather-api-h{revision}",
            ["creationTimestamp"] = createdAt,
            ["annotations"] = new JsonObject { ["deployment.kubernetes.io/revision"] = revision.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            ["ownerReferences"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "Deployment", ["name"] = "weather-api", ["uid"] = owner, ["controller"] = true }),
        },
        ["spec"] = new JsonObject { ["template"] = Template(image, revision, restartedAt) },
    };

    private void Deployment(JsonObject template, bool paused = false, params JsonObject[] replicaSets)
    {
        _deployment = new JsonObject
        {
            ["metadata"] = new JsonObject
            {
                ["name"] = "weather-api", ["uid"] = "uid-weather-api", ["resourceVersion"] = "77",
                ["annotations"] = new JsonObject { ["deployment.kubernetes.io/revision"] = "3" },
            },
            ["spec"] = new JsonObject
            {
                ["paused"] = paused,
                ["selector"] = new JsonObject { ["matchLabels"] = new JsonObject { ["app"] = "weather-api" } },
                ["template"] = template,
            },
        }.ToJsonString();
        _replicaSets = new JsonObject { ["items"] = new JsonArray([.. replicaSets.Cast<JsonNode>()]) }.ToJsonString();
    }

    [Fact]
    public async Task A_rollback_restores_the_previous_version_not_the_previous_restart()
    {
        // v1 for weeks, v2 released half an hour ago and restarted since: the previous version is v1.
        Deployment(Template("weather:2", restartedAt: "2029-12-31T23:50:00Z"), paused: false,
            ReplicaSet(1, "2029-11-01T00:00:00Z", "weather:1"),
            ReplicaSet(2, "2029-12-31T23:30:00Z", "weather:2"),
            ReplicaSet(3, "2029-12-31T23:50:00Z", "weather:2", restartedAt: "2029-12-31T23:50:00Z"),
            ReplicaSet(9, "2029-12-31T23:55:00Z", "other:1", owner: "uid-other"));    // another deployment's
        var (server, caPath) = await StartApiServerAsync();
        await using var host = await StartHostAsync(server, caPath, p => p.RollbackDeployment("weather-api", ReleasedWithin, requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.True(run.Steps.Single().Succeeded, run.Steps.Single().Error?.ToString());
        var requests = _requests.ToArray();
        Assert.Equal(
            [("GET", "/apis/apps/v1/namespaces/weather/deployments/weather-api"), ("GET", "/apis/apps/v1/namespaces/weather/replicasets"),
             ("PATCH", "/apis/apps/v1/namespaces/weather/deployments/weather-api")],
            requests.Select(r => (r.Method, r.Path)));
        Assert.Equal("application/json-patch+json", requests[2].ContentType);

        var patch = JsonDocument.Parse(requests[2].Body).RootElement;
        Assert.Equal(("test", "/metadata/resourceVersion", "77"),
            (patch[0].GetProperty("op").GetString(), patch[0].GetProperty("path").GetString(), patch[0].GetProperty("value").GetString()));
        Assert.Equal(("replace", "/spec/template"), (patch[1].GetProperty("op").GetString(), patch[1].GetProperty("path").GetString()));
        var template = patch[1].GetProperty("value");
        Assert.Equal("weather:1", template.GetProperty("spec").GetProperty("containers")[0].GetProperty("image").GetString());
        Assert.False(template.GetProperty("metadata").GetProperty("labels").TryGetProperty("pod-template-hash", out _));
    }

    [Theory]
    [InlineData("old", "released")]
    [InlineData("rolled-back", "already been rolled back")]
    [InlineData("rolling-back", "already been rolled back")]
    [InlineData("paused", "paused")]
    [InlineData("restarts-only", "no earlier version")]
    public async Task A_rollback_is_refused_when_it_would_not_undo_a_recent_release(string state, string expected)
    {
        switch (state)
        {
            case "old":             // v2 has run for months: the problem is not its release
                Deployment(Template("weather:2"), false, ReplicaSet(1, "2029-01-01T00:00:00Z", "weather:1"), ReplicaSet(2, "2029-06-01T00:00:00Z", "weather:2"));
                break;
            case "rolled-back":     // v1 runs again (its ReplicaSet reused as revision 3): "back" would be v2
                Deployment(Template("weather:1"), false, ReplicaSet(3, "2029-12-31T23:00:00Z", "weather:1"), ReplicaSet(2, "2029-12-31T23:30:00Z", "weather:2"));
                break;
            case "rolling-back":    // v1 applied again a moment ago: the controller has not numbered its revision yet
                Deployment(Template("weather:1"), false, ReplicaSet(1, "2029-12-31T23:00:00Z", "weather:1"), ReplicaSet(2, "2029-12-31T23:30:00Z", "weather:2"));
                break;
            case "paused":
                Deployment(Template("weather:2"), true, ReplicaSet(1, "2029-11-01T00:00:00Z", "weather:1"), ReplicaSet(2, "2029-12-31T23:30:00Z", "weather:2"));
                break;
            default:                // only restarts of the same version
                Deployment(Template("weather:2", restartedAt: "2029-12-31T23:50:00Z"), false,
                    ReplicaSet(2, "2029-12-31T23:30:00Z", "weather:2"), ReplicaSet(3, "2029-12-31T23:50:00Z", "weather:2", restartedAt: "2029-12-31T23:50:00Z"));
                break;
        }

        var (server, caPath) = await StartApiServerAsync();
        await using var host = await StartHostAsync(server, caPath, p => p.RollbackDeployment("weather-api", ReleasedWithin, requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        Assert.Contains(expected, run.Steps.Single().Error!.Message);
        Assert.All(_requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task A_rollback_fails_when_the_deployment_changed_meanwhile()
    {
        _rollbackStatus = HttpStatusCode.UnprocessableEntity;    // the test operation on resourceVersion failed
        Deployment(Template("weather:2"), false, ReplicaSet(1, "2029-11-01T00:00:00Z", "weather:1"), ReplicaSet(2, "2029-12-31T23:30:00Z", "weather:2"));
        var (server, caPath) = await StartApiServerAsync();
        await using var host = await StartHostAsync(server, caPath, p => p.RollbackDeployment("weather-api", ReleasedWithin, requireApproval: false));

        host.Publish("weather-api", SignalSeverity.Unhealthy);
        var run = await host.WaitForRunAsync("weather-api-sick");

        var error = Assert.IsType<InvalidOperationException>(run.Steps.Single().Error);
        Assert.Contains("changed while", error.Message);
        Assert.IsType<KubernetesApiException>(error.InnerException);
    }

    /// <summary>A CA and a server certificate for localhost signed by it.</summary>
    private static (X509Certificate2 Ca, X509Certificate2 Server) Certificates(string serverName = "localhost")
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=homeostat-test-ca", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest($"CN={serverName}", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(serverName);
        if (serverName == "localhost")
        {
            names.AddIpAddress(IPAddress.Loopback);
        }

        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        using var signed = serverRequest.Create(ca, now.AddDays(-1), now.AddDays(29), [1, 2, 3, 4, 5, 6, 7, 8]);
        using var withKey = signed.CopyWithPrivateKey(serverKey);

        return (X509CertificateLoader.LoadCertificate(ca.Export(X509ContentType.Cert)),
            X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null));
    }
}
