namespace Homeostat.Tests;

/// <summary>
/// Tests that measure the memory of the whole process: xUnit runs this collection on its own, after the others, so the
/// allocations of tests running in parallel do not count in the measure.
/// </summary>
[CollectionDefinition(nameof(MemoryMeasurements), DisableParallelization = true)]
public sealed class MemoryMeasurements;
