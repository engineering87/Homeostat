using Homeostat.Healing;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>Asks for the approval of a step and waits for the answer, or for the request to expire.</summary>
internal sealed class ApprovalGate(
    HomeostatApprovals approvals,
    ObserverNotifier notifier,
    HomeostatOptions options,
    TimeProvider timeProvider,
    ILogger logger,
    StoreFailureLog storeFailures)
{
    /// <summary>
    /// Requests the approval of step <paramref name="index"/> of <paramref name="total"/> and returns how it was answered.
    /// <see cref="ApprovalStatus.Canceled"/> when the request could not be stored (fail closed: the step does not run).
    /// </summary>
    public async Task<ApprovalStatus> WaitAsync(HealingRun run, int index, int total, HealingStep step, CancellationToken cancellationToken)
    {
        var name = run.Name;
        var timeout = step.ApprovalTimeout ?? options.DefaultApprovalTimeout;
        var requestedAt = timeProvider.GetUtcNow();
        var request = new PendingApproval
        {
            Id = Guid.NewGuid().ToString("N"),
            ConditionName = name,
            Group = run.Group,
            Step = index,
            StepName = step.Name,
            RequestedAt = requestedAt,
            ExpiresAt = requestedAt + timeout,
            TriggeringSignal = run.Trigger,
        };
        Task<(ApprovalStatus Status, string? By)> decision;
        try
        {
            decision = await approvals.RegisterAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Nobody could answer a request the store does not have: fail closed, the step does not run.
            storeFailures.Log(name, ex, "Condition {Condition}: the store is unavailable; the approval cannot be requested.");
            return ApprovalStatus.Canceled;
        }

        logger.LogWarning(
            "Condition {Condition}: step {Step}/{Total} {Action} is waiting for approval {ApprovalId} until {ExpiresAt}.",
            name, index + 1, total, step.Name, request.Id, request.ExpiresAt);
        notifier.Notify(o => o.OnApprovalRequested(request));

        using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var expiry = Task.Delay(timeout, timeProvider, delayCts.Token);
            await Task.WhenAny(decision, expiry).ConfigureAwait(false);

            // Each call is a no-op if someone answered first; the decision task then carries the answer.
            if (cancellationToken.IsCancellationRequested)
            {
                await approvals.CancelAsync(request.Id).ConfigureAwait(false);
            }
            else if (!decision.IsCompleted)
            {
                await approvals.ExpireAsync(request.Id).ConfigureAwait(false);
            }

            delayCts.Cancel();
        }

        var (status, by) = await decision.ConfigureAwait(false);
        await approvals.ForgetAsync(request.Id).ConfigureAwait(false);

        // Notify before anything else, so every request in the audit trail is closed, even on shutdown.
        var resolution = new ApprovalResolution { Request = request, Status = status, ResolvedBy = by, ResolvedAt = timeProvider.GetUtcNow() };
        notifier.Notify(o => o.OnApprovalResolved(resolution));

        switch (status)
        {
            case ApprovalStatus.Approved:
                logger.LogWarning("Condition {Condition}: approval {ApprovalId} for {Action} granted by {By}.", name, request.Id, step.Name, by ?? "unknown");
                break;

            case ApprovalStatus.Rejected:
                logger.LogWarning("Condition {Condition}: approval {ApprovalId} for {Action} rejected by {By}.", name, request.Id, step.Name, by ?? "unknown");
                break;

            case ApprovalStatus.Expired:
                logger.LogError("Condition {Condition}: approval {ApprovalId} for {Action} expired. Manual intervention required.", name, request.Id, step.Name);
                break;

            default:
                logger.LogInformation("Condition {Condition}: approval {ApprovalId} for {Action} withdrawn.", name, request.Id, step.Name);
                cancellationToken.ThrowIfCancellationRequested();
                break;
        }

        return status;
    }
}
