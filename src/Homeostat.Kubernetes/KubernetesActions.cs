using System.Globalization;
using System.Text.Json.Nodes;
using Homeostat.Healing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Kubernetes;

internal static class KubernetesActions
{
    public static async Task RestartPodAsync(HealingContext context, int gracePeriodSeconds, RestartLimits limits, CancellationToken cancellationToken)
    {
        var api = context.Services.GetRequiredService<KubernetesApi>();
        var podPath = $"/api/v1/namespaces/{Segment(api.Namespace)}/pods/{Segment(api.PodName)}";

        // Only a pod that a controller recreates may be deleted: a bare pod would be gone for good.
        var pod = await api.GetAsync(podPath, cancellationToken).ConfigureAwait(false);
        var owners = pod?["metadata"]?["ownerReferences"] as System.Text.Json.Nodes.JsonArray;
        if (owners is null || !owners.Any(o => o?["controller"]?.GetValue<bool>() == true))
        {
            throw new InvalidOperationException(
                $"Pod {api.PodName} has no controller (Deployment, ReplicaSet, StatefulSet): deleting it would not restart it.");
        }

        if (api.Options.PodNameFromHostName)
        {
            Log(context).LogWarning("The pod name comes from HOSTNAME; set POD_NAME with the downward API to be sure it is this pod.");
        }

        await RestartGuard.EnsureAllowedAsync(context, limits, cancellationToken).ConfigureAwait(false);
        Log(context).LogCritical("Evicting pod {Pod} in {Namespace} for condition {Condition}: its controller starts a new one.",
            api.PodName, api.Namespace, context.ConditionName);

        // An eviction, not a delete: the PodDisruptionBudgets apply, so replicas restarting for the same reason at the
        // same moment can never take the whole workload down together.
        try
        {
            await api.PostAsync(
                $"{podPath}/eviction",
                new JsonObject
                {
                    ["apiVersion"] = "policy/v1",
                    ["kind"] = "Eviction",
                    ["metadata"] = new JsonObject { ["name"] = api.PodName, ["namespace"] = api.Namespace },
                    ["deleteOptions"] = new JsonObject { ["gracePeriodSeconds"] = gracePeriodSeconds },
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (KubernetesApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException(
                $"Pod {api.PodName} was not restarted: a PodDisruptionBudget does not allow another disruption now.", ex);
        }
    }

    public static async Task RolloutRestartAsync(HealingContext context, string deployment, CancellationToken cancellationToken)
    {
        var api = context.Services.GetRequiredService<KubernetesApi>();
        var now = (context.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        Log(context).LogWarning("Rollout restart of deployment {Deployment} in {Namespace} for condition {Condition}.",
            deployment, api.Namespace, context.ConditionName);

        // What "kubectl rollout restart" does: a new pod template annotation makes the deployment replace its pods.
        await api.PatchAsync(
            $"/apis/apps/v1/namespaces/{Segment(api.Namespace)}/deployments/{Segment(deployment)}",
            new JsonObject
            {
                ["spec"] = new JsonObject
                {
                    ["template"] = new JsonObject
                    {
                        ["metadata"] = new JsonObject
                        {
                            ["annotations"] = new JsonObject
                            {
                                // Sub-second precision: two restarts in the same second still roll out twice.
                                ["kubectl.kubernetes.io/restartedAt"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffK", CultureInfo.InvariantCulture),
                            },
                        },
                    },
                },
            },
            "application/strategic-merge-patch+json",
            cancellationToken).ConfigureAwait(false);
    }

    internal const string RevisionAnnotation = "deployment.kubernetes.io/revision";
    private const string RestartedAtAnnotation = "kubectl.kubernetes.io/restartedAt";
    private const string TemplateHashLabel = "pod-template-hash";

    public static async Task RollbackAsync(HealingContext context, string deployment, TimeSpan releasedWithin, CancellationToken cancellationToken)
    {
        var api = context.Services.GetRequiredService<KubernetesApi>();
        var now = (context.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var namespacePath = $"/apis/apps/v1/namespaces/{Segment(api.Namespace)}";
        var deploymentPath = $"{namespacePath}/deployments/{Segment(deployment)}";

        var current = await api.GetAsync(deploymentPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Deployment {deployment} was not found.");
        if (current["spec"]?["paused"]?.GetValue<bool>() == true)
        {
            // What kubectl refuses too: someone is driving this rollout by hand.
            throw new InvalidOperationException($"Deployment {deployment} is paused: someone is managing its rollout, so Homeostat leaves it as it is.");
        }

        var uid = current["metadata"]?["uid"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"Deployment {deployment} has no uid: is ApiServer a Kubernetes API server?");
        var resourceVersion = current["metadata"]?["resourceVersion"]?.GetValue<string>();
        var currentTemplate = current["spec"]?["template"]
            ?? throw new InvalidOperationException($"Deployment {deployment} has no pod template.");

        // The deployment's ReplicaSets, one per version of its pod template, newest revision first. The label selector
        // only narrows the list: the controller owner reference decides.
        var selector = current["spec"]?["selector"]?["matchLabels"] is JsonObject labels && labels.Count > 0
            ? "?labelSelector=" + Uri.EscapeDataString(string.Join(',', labels.Select(l => $"{l.Key}={l.Value?.GetValue<string>()}")))
            : string.Empty;
        var list = await api.GetAsync($"{namespacePath}/replicasets{selector}", cancellationToken).ConfigureAwait(false);
        var revisions = (list?["items"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(rs => (rs["metadata"]?["ownerReferences"] as JsonArray ?? [])
                .Any(o => o?["uid"]?.GetValue<string>() == uid && o?["controller"]?.GetValue<bool>() == true))
            .Select(Revision)
            .Where(r => r.Number > 0 && r.Template is not null)
            .OrderByDescending(r => r.Number)
            .ToList();

        // A version is a pod template up to restarts: a rollout restart only changes an annotation, so going back to the
        // revision before a restart would restart the same version again. The previous version is the newest revision of
        // another version.
        var version = Normalize(currentTemplate);
        var sameVersion = revisions.Where(r => JsonNode.DeepEquals(Normalize(r.Template!), version)).ToList();
        var target = revisions.Find(r => !sameVersion.Contains(r));
        if (target.Template is null)
        {
            throw new InvalidOperationException(
                $"Deployment {deployment} has no earlier version to roll back to (its old ReplicaSets are gone, or they differ only by restarts: see revisionHistoryLimit).");
        }

        // The current version was released when its first ReplicaSet was created. A version rolled back to reuses its old
        // ReplicaSet, so it counts from its first release. No ReplicaSet yet: its template was applied a moment ago.
        var releasedAt = sameVersion.Count == 0 ? now : sameVersion.Min(r => r.CreatedAt);
        if (now - releasedAt > releasedWithin)
        {
            throw new InvalidOperationException(
                $"Deployment {deployment} runs a version released {Describe(now - releasedAt)} ago, more than {Describe(releasedWithin)}: "
                + "rolling back would not undo a recent release.");
        }

        // A rollback never rolls forward: when the previous version is newer than the current one, the deployment has
        // already been rolled back (by Homeostat or a person, even if the controller has not numbered the revision yet),
        // and going "back" would restore the version removed.
        if (target.CreatedAt >= releasedAt)
        {
            throw new InvalidOperationException(
                $"Deployment {deployment} has already been rolled back: its previous revision ({target.Number}) is a newer version than the one it runs.");
        }

        var currentRevision = current["metadata"]?["annotations"]?[RevisionAnnotation]?.GetValue<string>() ?? "?";
        Log(context).LogWarning("Rolling back deployment {Deployment} in {Namespace} from revision {Current} to revision {Target} for condition {Condition}.",
            deployment, api.Namespace, currentRevision, target.Number, context.ConditionName);

        // What "kubectl rollout undo" does: the deployment gets the pod template of the earlier ReplicaSet (without the
        // hash label the controller adds), and the controller scales that ReplicaSet back up. A JSON patch replaces the
        // template exactly, and its test makes the change conditional on the version read above.
        var template = target.Template!.DeepClone();
        (template["metadata"]?["labels"] as JsonObject)?.Remove(TemplateHashLabel);
        var patch = new JsonArray();
        if (resourceVersion is not null)
        {
            patch.Add((JsonNode)new JsonObject { ["op"] = "test", ["path"] = "/metadata/resourceVersion", ["value"] = resourceVersion });
        }

        patch.Add((JsonNode)new JsonObject { ["op"] = "replace", ["path"] = "/spec/template", ["value"] = template });
        try
        {
            await api.PatchAsync(deploymentPath, patch, "application/json-patch+json", cancellationToken).ConfigureAwait(false);
        }
        catch (KubernetesApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity)
        {
            throw new InvalidOperationException(
                $"Deployment {deployment} was not rolled back: it changed while Homeostat was reading it (a rollout, or a person). {ex.Message}", ex);
        }
    }

    private static (long Number, DateTimeOffset CreatedAt, JsonNode? Template) Revision(JsonObject replicaSet)
    {
        var metadata = replicaSet["metadata"];
        var number = long.TryParse(metadata?["annotations"]?[RevisionAnnotation]?.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var created = DateTimeOffset.TryParse(metadata?["creationTimestamp"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : DateTimeOffset.MinValue;
        return (number, created, replicaSet["spec"]?["template"]);
    }

    /// <summary>A pod template without what changes between ReplicaSets of the same version: the hash label and the restart annotation.</summary>
    private static JsonNode Normalize(JsonNode template)
    {
        var copy = template.DeepClone();
        foreach (var (map, key) in new[] { ("labels", TemplateHashLabel), ("annotations", RestartedAtAnnotation) })
        {
            if (copy["metadata"] is JsonObject metadata && metadata[map] is JsonObject values)
            {
                values.Remove(key);
                if (values.Count == 0)
                {
                    metadata.Remove(map);
                }
            }
        }

        return copy;
    }

    private static string Describe(TimeSpan span) => span.TotalHours >= 1
        ? span.TotalHours.ToString("0.#", CultureInfo.InvariantCulture) + " hours"
        : span.TotalMinutes.ToString("0", CultureInfo.InvariantCulture) + " minutes";

    // A deployment that is rolling out changes its scale subresource's version all the time: a conditional update can
    // answer 409 a few times in a row. Each attempt reads again and decides again (direction and bounds included).
    internal const int ScaleAttempts = 4;

    public static async Task ScaleAsync(HealingContext context, string deployment, int by, int minimum, int maximum, CancellationToken cancellationToken)
    {
        var api = context.Services.GetRequiredService<KubernetesApi>();
        var path = $"/apis/apps/v1/namespaces/{Segment(api.Namespace)}/deployments/{Segment(deployment)}/scale";
        for (var attempt = 1; ; attempt++)
        {
            var scale = await api.GetAsync(path, cancellationToken).ConfigureAwait(false);
            var current = scale?["spec"]?["replicas"]?.GetValue<int>() ?? 0;

            // Only in the asked direction: a deployment already above the maximum is not scaled in by a scale-out step.
            var target = by > 0 ? Math.Min(current + by, maximum) : Math.Max(current + by, minimum);
            if (by > 0 ? target <= current : target >= current)
            {
                throw new InvalidOperationException(
                    $"Deployment {deployment} has {current} replicas: this step cannot scale it {(by > 0 ? "out" : "in")} within {minimum} to {maximum}.");
            }

            Log(context).LogWarning("Scaling deployment {Deployment} in {Namespace} from {Current} to {Target} replicas for condition {Condition}.",
                deployment, api.Namespace, current, target, context.ConditionName);

            // resourceVersion makes the change conditional: a concurrent change answers 409 instead of being overwritten.
            var resourceVersion = scale?["metadata"]?["resourceVersion"]?.GetValue<string>();
            var patch = new JsonObject { ["spec"] = new JsonObject { ["replicas"] = target } };
            if (resourceVersion is not null)
            {
                patch["metadata"] = new JsonObject { ["resourceVersion"] = resourceVersion };
            }

            try
            {
                await api.PatchAsync(path, patch, "application/merge-patch+json", cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (KubernetesApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict && attempt < ScaleAttempts)
            {
                Log(context).LogInformation("Deployment {Deployment} changed while it was being scaled; reading it again.", deployment);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static async Task SetUnschedulableAsync(HealingContext context, bool unschedulable, CancellationToken cancellationToken)
    {
        var api = context.Services.GetRequiredService<KubernetesApi>();
        if (unschedulable)
        {
            // A node someone already cordoned (for example during a drain) is left alone: cordoning it again would
            // register an uncordon that undoes their work.
            var node = await api.GetAsync($"/api/v1/nodes/{Segment(api.NodeName)}", cancellationToken).ConfigureAwait(false);
            if (node?["spec"]?["unschedulable"]?.GetValue<bool>() == true)
            {
                throw new InvalidOperationException($"Node {api.NodeName} is already cordoned: Homeostat leaves it as it is.");
            }
        }

        Log(context).LogWarning("{Action} node {Node} for condition {Condition}.",
            unschedulable ? "Cordoning" : "Uncordoning", api.NodeName, context.ConditionName);
        await api.PatchAsync(
            $"/api/v1/nodes/{Segment(api.NodeName)}",
            new JsonObject { ["spec"] = new JsonObject { ["unschedulable"] = unschedulable } },
            "application/merge-patch+json",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Names go in URL paths: they are valid Kubernetes names (no '/', no dot segments), and escaped anyway.</summary>
    internal static string Segment(string value) => Uri.EscapeDataString(value);

    private static ILogger Log(HealingContext context)
        => context.Services.GetService<ILoggerFactory>()?.CreateLogger("Homeostat.Kubernetes")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
}
