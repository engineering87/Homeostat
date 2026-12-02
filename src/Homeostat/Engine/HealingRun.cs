using Homeostat.Conditions;
using Homeostat.Healing;
using Homeostat.Signals;

namespace Homeostat.Engine;

/// <summary>
/// One healing run, as it started: what the components of the runner need to know about it. The group and its
/// guardrails are the ones of the start, and stay the run's even if a reload moves the condition meanwhile.
/// </summary>
internal sealed class HealingRun(
    ConditionTracker tracker,
    HealingPlan plan,
    Signal trigger,
    string stateKey,
    string? group,
    Guardrails.HealingGroup? guardrails,
    CancellationToken hostStopping)
{
    /// <summary>Identifies the run in its results, traces and history.</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public ConditionTracker Tracker => tracker;

    public HealingPlan Plan => plan;

    /// <summary>The condition's name.</summary>
    public string Name => plan.ConditionName;

    public Signal Trigger => trigger;

    /// <summary>The plan's key in the store (see <see cref="RunAdmission.StateKey"/>).</summary>
    public string StateKey => stateKey;

    /// <summary>The condition's healing group as the run started, or <c>null</c>.</summary>
    public string? Group => group;

    /// <summary>The group's guardrails as the run started; <c>null</c> without a group, or for a group not configured.</summary>
    public Guardrails.HealingGroup? Guardrails => guardrails;

    /// <summary>Whether the plan runs once per cluster, under a lease.</summary>
    public bool IsCluster => plan.Scope == PlanScope.Cluster;

    /// <summary>
    /// The host stopping. The run itself stops with its own token (for a cluster run, also when the lease is lost); what
    /// outlives the run, such as the hold of a switch, stops only with this one.
    /// </summary>
    public CancellationToken HostStopping => hostStopping;

    /// <summary>The results of the steps executed so far, in order.</summary>
    public List<HealingStepResult> Steps { get; } = [];
}
