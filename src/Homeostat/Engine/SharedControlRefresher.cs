using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Homeostat.Engine;

/// <summary>Reads the control state at startup and then periodically, so changes made on other instances apply here.</summary>
internal sealed class SharedControlRefresher(
    SharedControl control, IOptions<HomeostatOptions> options, TimeProvider timeProvider, ILogger<SharedControlRefresher> logger,
    HomeostatSwitches? switches = null) : BackgroundService
{
    internal static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(5);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // The guardrails are fixed from now on (see HomeostatOptions.Freeze).
        options.Value.Freeze();

        // A pause set before this instance started applies from its first signal. Until the state is read, Homeostat
        // counts as paused (see HomeostatControl.PauseReason), so a store unreachable at startup delays healing
        // rather than letting it run through a pause it cannot see.
        // The application's startup waits a few seconds at most: past that the refresh goes on in the background.
        try
        {
            await Task.Run(() => control.TryRefreshAsync(cancellationToken), CancellationToken.None).WaitAsync(StartupWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Still paused (state unknown) until the read completes.
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // The application switches this process holds are released by the other instances as soon as their condition
        // is not active there, instead of after the renewal lapses.
        if (switches is not null)
        {
            try
            {
                await switches.AbandonOwnershipAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort: the renewal lapses anyway.
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.ControlRefreshInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Until the state is first read, retry sooner: healing waits for it.
            var delay = control.IsKnown ? interval : TimeSpan.FromSeconds(Math.Min(1, interval.TotalSeconds));
            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (await control.TryRefreshAsync(stoppingToken).ConfigureAwait(false) && switches is not null)
                {
                    await switches.MaintainOwnershipAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never out of a background service (it would stop the application): the next refresh tries again.
                logger.LogError(ex, "Refreshing the Homeostat control state failed.");
            }
        }
    }
}
