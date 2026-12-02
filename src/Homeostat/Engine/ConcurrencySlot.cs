namespace Homeostat.Engine;

/// <summary>
/// A run's claim on <see cref="HomeostatOptions.MaxConcurrentHealings"/> and, for a group with a limit, on
/// <see cref="HealingGroupOptions.MaxConcurrentHealings"/>: each released at most once. The group's slot is taken
/// first and the global one second, so a run waiting for its busy group never holds a global slot that another
/// group could use; they are released in the reverse order. A wait canceled after the group's slot was taken leaves
/// it held until <see cref="Release"/>, which the run always calls.
/// </summary>
internal sealed class ConcurrencySlot(SemaphoreSlim global, SemaphoreSlim? group)
{
    private bool _heldGlobal;
    private bool _heldGroup;

    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        if (group is not null && !_heldGroup)
        {
            await group.WaitAsync(cancellationToken).ConfigureAwait(false);
            _heldGroup = true;
        }

        if (!_heldGlobal)
        {
            await global.WaitAsync(cancellationToken).ConfigureAwait(false);
            _heldGlobal = true;
        }
    }

    public void Release()
    {
        if (_heldGlobal)
        {
            _heldGlobal = false;
            global.Release();
        }

        if (_heldGroup)
        {
            _heldGroup = false;
            group!.Release();
        }
    }
}
