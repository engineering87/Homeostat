using Homeostat.Healing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Engine;

/// <summary>
/// Executes one step of a plan: its action, the claim on its switch, the verifier, and the compensating action when the
/// action did not heal or timed out. Every call into the application is bounded (see <see cref="BoundedInvoker"/>).
/// </summary>
internal sealed class StepExecutor(
    HomeostatOptions options,
    ActionBudgets budgets,
    SwitchClaims switchClaims,
    HealingTelemetry telemetry,
    TimeProvider timeProvider,
    ILogger logger)
{
    private readonly BoundedInvoker _invoker = new(logger);

    /// <summary>
    /// Executes step <paramref name="index"/> of <paramref name="total"/> with the services of <paramref name="scope"/>.
    /// <c>StillRunning</c>: the action, abandoned at its timeout, still runs and could still apply its change, so the run
    /// must not escalate on top of it.
    /// </summary>
    public async Task<(HealingStepResult Result, bool StillRunning)> ExecuteAsync(
        HealingRun run, int index, int total, HealingStep step, StepScope scope, CancellationToken cancellationToken)
    {
        var name = run.Name;
        var tracker = run.Tracker;
        var context = new HealingContext(
            name, run.Trigger, index, step.Name, timeProvider.GetUtcNow(), scope.ServiceProvider, tracker.Snapshot)
        {
            ClearAfter = tracker.Definition.ClearAfter,
            IsClusterPlan = run.IsCluster,
        };

        logger.LogWarning(
            "Condition {Condition}: executing step {Step}/{Total} {Action}.",
            name, index + 1, total, step.Name);
        telemetry.RecordAction(run, step.Name, dryRun: false);

        var turnedOnByHand = switchClaims.TurnedOnByHand(run, step);
        var (executed, error) = await TryExecuteAsync(context, step, scope, cancellationToken).ConfigureAwait(false);
        context.ActionCompletedAt = timeProvider.GetUtcNow();

        if (!executed)
        {
            // The action timed out: part of it may have taken effect (a request accepted, then no answer), so its
            // compensating action runs too, and the escalation does not start from a half-done change. An action that
            // threw is not compensated: it may have refused on purpose (an origin someone else disabled).
            bool? undoneAfterFailure = null;
            var stillRunning = false;
            if (error is TimeoutException && step.ResolveUndo is { } undoAfterFailure && !cancellationToken.IsCancellationRequested)
            {
                // An action abandoned at its timeout may still apply its change: undoing it meanwhile could be
                // overwritten by it. Compensate once it has ended, waiting at most the compensation's own timeout.
                stillRunning = !await WhenAbandonedActionEndedAsync(context, step, cancellationToken).ConfigureAwait(false);
                undoneAfterFailure = stillRunning
                    ? false
                    : await TryUndoAsync(run, context, step, undoAfterFailure, scope, cancellationToken).ConfigureAwait(false);
            }

            return (new HealingStepResult
            {
                RunId = run.Id,
                ConditionName = name,
                Group = run.Group,
                Step = index,
                Name = step.Name,
                Succeeded = false,
                Error = error,
                UndoSucceeded = undoneAfterFailure,
            }, stillRunning);
        }

        await switchClaims.ClaimAsync(run, step, turnedOnByHand).ConfigureAwait(false);

        var (verification, verificationError) = await VerifyAsync(run, context, step, scope, cancellationToken).ConfigureAwait(false);

        bool? undone = null;
        if (verification == VerificationOutcome.NotHealed && step.ResolveUndo is { } resolveUndo)
        {
            undone = await TryUndoAsync(run, context, step, resolveUndo, scope, cancellationToken).ConfigureAwait(false);
        }

        return (new HealingStepResult
        {
            RunId = run.Id,
            ConditionName = name,
            Group = run.Group,
            Step = index,
            Name = step.Name,
            Succeeded = true,
            Verification = verification,
            Error = verificationError,
            UndoSucceeded = undone,
        }, false);
    }

    private async Task<(bool Executed, Exception? Error)> TryExecuteAsync(
        HealingContext context,
        HealingStep step,
        StepScope scope,
        CancellationToken cancellationToken)
    {
        var timeout = step.ActionTimeout ?? options.DefaultActionTimeout;

        // The timeout follows the TimeProvider, so it can be tested with simulated time.
        using var timeoutCts = new CancellationTokenSource(timeout, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var action = step.Resolve(scope.ServiceProvider);
            await _invoker.RunAsync(context.ConditionName, step.Name, () => action.ExecuteAsync(context, linkedCts.Token), linkedCts.Token, scope).ConfigureAwait(false);
            return (true, null);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError("Condition {Condition}: {Action} timed out.", context.ConditionName, step.Name);
            return (false, new TimeoutException($"Step '{step.Name}' did not complete within {timeout}.", ex));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Includes cancellations raised by the action itself (for example its own HttpClient timeout).
            logger.LogError(ex, "Condition {Condition}: {Action} threw an exception.", context.ConditionName, step.Name);
            return (false, ex);
        }
    }

    /// <summary>
    /// Runs the plan's verifier after the step's action. A verifier that throws, never returns, or returns a value that
    /// is not a <see cref="VerificationOutcome"/> makes the outcome <see cref="VerificationOutcome.Inconclusive"/>; the
    /// error, if any, is returned with it.
    /// </summary>
    private async Task<(VerificationOutcome Outcome, Exception? Error)> VerifyAsync(
        HealingRun run, HealingContext context, HealingStep step, StepScope scope, CancellationToken cancellationToken)
    {
        var name = run.Name;
        var verifierType = run.Plan.VerifierType ?? typeof(ConditionClearedVerifier);
        var timeout = step.VerificationTimeout ?? options.DefaultVerificationTimeout;
        VerificationOutcome verification;
        Exception? verificationError = null;
        try
        {
            // Resolved inside the try: a verifier whose constructor throws makes the result Inconclusive, like one that
            // throws when called, and the step's result is kept.
            var verifier = (IHealingVerifier)scope.ServiceProvider.GetRequiredService(verifierType);

            // The verifier gets its timeout; Homeostat waits at most twice as long, plus ClearAfter (the default verifier
            // waits for a recovery in progress to hold), so one that never returns cannot hold the run, its concurrency
            // slot or the shutdown.
            var verificationLimitSpan = Guardrails.TimerLimits.Clamp(timeout + timeout + run.Tracker.Definition.ClearAfter);
            using var verificationDeadline = new CancellationTokenSource(verificationLimitSpan, timeProvider);
            using var verificationLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, verificationDeadline.Token);
            var what = $"the verification after {step.Name}";
            if (_invoker.StillRunning(name, what) is not null)
            {
                // Like an action: a verifier abandoned earlier and still running is not started again.
                throw new TimeoutException($"The verifier after '{step.Name}' is not started: its previous call, abandoned at its timeout, is still running.");
            }

            // The verifier's token is canceled at Homeostat's own limit, so one that honours it is not left running.
            var verifyToken = verificationLimit.Token;
            var verifying = Task.Run(() => verifier.VerifyAsync(context, timeout, verifyToken), CancellationToken.None);
            try
            {
                verification = await verifying.WaitAsync(verificationLimit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !verifying.IsCompleted)
            {
                // Stopping (or the lease lost) while it still runs: its services stay until it ends.
                scope.Hold(verifying);
                throw;
            }
            catch (OperationCanceledException) when (verificationDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await _invoker.AbandonIfStillRunningAsync(name, what, verifying, scope).ConfigureAwait(false);
                throw new TimeoutException($"The verifier after '{step.Name}' did not return within {verificationLimitSpan} (twice its timeout, plus ClearAfter).");
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A broken verifier must not hide the step: the result cannot be judged, so stop escalating.
            logger.LogError(ex, "Condition {Condition}: verification after {Action} threw an exception.", name, step.Name);
            verification = VerificationOutcome.Inconclusive;
            verificationError = ex;
        }

        if (verification is not (VerificationOutcome.Healed or VerificationOutcome.NotHealed or VerificationOutcome.Inconclusive))
        {
            // For example default(VerificationOutcome): not evidence either way, so neither stop as healed nor escalate.
            logger.LogError(
                "Condition {Condition}: the verifier after {Action} returned {Value}, which is not a VerificationOutcome; treated as Inconclusive.",
                name, step.Name, (int)verification);
            verification = VerificationOutcome.Inconclusive;
        }

        return (verification, verificationError);
    }

    /// <summary>
    /// Whether the action of the step is not running any more, waiting for it at most the compensation's timeout when it
    /// was abandoned at its own timeout and still runs. <c>false</c> (it still runs): the compensation is not run, since
    /// the action could apply its change after it.
    /// </summary>
    private async Task<bool> WhenAbandonedActionEndedAsync(HealingContext context, HealingStep step, CancellationToken cancellationToken)
    {
        if (_invoker.StillRunning(context.ConditionName, step.Name) is not { } action)
        {
            return true;
        }

        var timeout = step.ActionTimeout ?? options.DefaultActionTimeout;
        logger.LogWarning(
            "Condition {Condition}: {Action} still runs after its timeout; compensating with {Undo} once it ends (waiting at most {Timeout}).",
            context.ConditionName, step.Name, step.UndoName, timeout);
        // Only that it ended matters, not how (its failure was observed when it was abandoned).
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            await Task.WhenAny(action, Task.Delay(timeout, timeProvider, wait.Token)).ConfigureAwait(false);
            await wait.CancelAsync().ConfigureAwait(false);
        }

        if (action.IsCompleted)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        logger.LogError(
            "Condition {Condition}: {Action} was still running {Timeout} after its timeout; {Undo} is not run, since the action could "
            + "apply its change after it. Manual intervention required.",
            context.ConditionName, step.Name, timeout, step.UndoName);
        return false;
    }

    /// <summary>Runs the compensating action: <c>true</c> or <c>false</c> as it completed or failed, <c>null</c> when it was not run.</summary>
    private async Task<bool?> TryUndoAsync(
        HealingRun run,
        HealingContext context,
        HealingStep step,
        Func<IServiceProvider, IHealingAction> resolveUndo,
        StepScope scope,
        CancellationToken cancellationToken)
    {
        // The compensating action reverts what this run just changed: the pause, the maintenance windows and the budgets
        // (the global one and the group's), which keep Homeostat from making new changes, never block it. It still
        // counts in both budgets, best effort.
        await budgets.CountCompensationAsync(run, cancellationToken).ConfigureAwait(false);

        var timeout = step.ActionTimeout ?? options.DefaultActionTimeout;
        using var timeoutCts = new CancellationTokenSource(timeout, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        logger.LogWarning("Condition {Condition}: {Action} did not heal or failed; compensating with {Undo}.", context.ConditionName, step.Name, step.UndoName);
        try
        {
            var undo = resolveUndo(scope.ServiceProvider);
            await _invoker.RunAsync(context.ConditionName, step.UndoName ?? "undo", () => undo.ExecuteAsync(context, linkedCts.Token), linkedCts.Token, scope).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Condition {Condition}: compensating action {Undo} failed.", context.ConditionName, step.UndoName);
            return false;
        }
    }
}
