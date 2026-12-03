using Homeostat.Persistence;

namespace Homeostat.Tests;

/// <summary>
/// The file store: a change it cannot write is undone, one store at a time uses a file, an unreadable or incomplete file
/// does not stop the application, and idle plans are forgotten after the retention.
/// </summary>
public class FileStoreTests
{
    private static string TempFile() => Path.Combine(Directory.CreateTempSubdirectory("homeostat-").FullName, "state.json");

    [Fact]
    public async Task A_file_store_change_that_cannot_be_written_is_undone()
    {
        var path = TempFile();
        using var store = new FileHomeostatStore(path);
        var now = DateTimeOffset.UtcNow;
        Assert.True(await store.TryConsumeBudgetAsync(now, 10, TimeSpan.FromHours(1)));

        // The temporary file cannot be created: the write fails.
        Directory.CreateDirectory(path + ".tmp");
        await Assert.ThrowsAnyAsync<Exception>(() => store.TryConsumeBudgetAsync(now, 10, TimeSpan.FromHours(1)).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => store.AppendConditionEventAsync(
            new ConditionEventRecord { ConditionName = "feed-down", Kind = ConditionEventKind.Activated, At = now, Instance = "a" }, 10).AsTask());

        Directory.Delete(path + ".tmp");
        Assert.Equal(1, await store.GetBudgetUsedAsync(now, TimeSpan.FromHours(1)));
        Assert.Empty(await store.GetConditionEventsAsync(10));
    }

    [Fact]
    public void A_second_file_store_on_the_same_file_fails_at_once()
    {
        var path = TempFile();
        using var first = new FileHomeostatStore(path);

        var error = Assert.Throws<IOException>(() => new FileHomeostatStore(path));
        Assert.Contains("in use by another process", error.Message);

        first.Dispose();
        using var second = new FileHomeostatStore(path);
    }

    [Fact]
    public async Task A_file_with_null_records_does_not_prevent_startup()
    {
        var path = TempFile();
        await File.WriteAllTextAsync(path, """{ "plans": { "a": null }, "switches": [null], "runs": [null], "conditions": [null], "budget": [] }""");

        using var store = new FileHomeostatStore(path);

        Assert.Empty(await store.GetRecentRunsAsync(10));
        Assert.Empty(await store.GetConditionEventsAsync(10));
        Assert.Empty((await store.GetControlStateAsync()).Switches);
        Assert.Equal(PlanState.Empty, await store.GetPlanStateAsync("a"));
    }

    [Fact]
    public async Task An_unreadable_store_file_starts_the_store_paused()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homeostat-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, "{ \"pause\": ");
            using (var store = new FileHomeostatStore(path))
            {
                var pause = (await store.GetControlStateAsync()).Pause;
                Assert.NotNull(pause);
                Assert.Null(pause!.Until);
                Assert.Contains("store file unreadable", pause.By!);
                Assert.True(File.Exists(path + ".corrupt"));
            }

            // Written to the new file: it survives a restart, until a person resumes.
            using (var reopened = new FileHomeostatStore(path))
            {
                Assert.NotNull((await reopened.GetControlStateAsync()).Pause);
                Assert.True(await reopened.TrySetPauseAsync(null, DateTimeOffset.UtcNow));
            }

            using var resumed = new FileHomeostatStore(path);
            Assert.Null((await resumed.GetControlStateAsync()).Pause);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".corrupt");
            File.Delete(path + ".lock");
        }
    }

    [Fact]
    public async Task The_file_store_forgets_idle_plans_after_the_configured_retention()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homeostat-{Guid.NewGuid():N}.json");
        try
        {
            using (var store = new FileHomeostatStore(path))
            {
                await store.UpdatePlanStateAsync("old", new PlanStateUpdate { LastRunEndedAt = DateTimeOffset.UtcNow.AddDays(-10) });
                await store.UpdatePlanStateAsync("recent", new PlanStateUpdate { LastRunEndedAt = DateTimeOffset.UtcNow.AddDays(-1) });
            }

            using (var withDefault = new FileHomeostatStore(path))
            {
                Assert.NotNull((await withDefault.GetPlanStateAsync("old")).LastRunEndedAt);
            }

            using (var withWeek = new FileHomeostatStore(path, new FileStoreOptions { PlanStateRetention = TimeSpan.FromDays(7) }))
            {
                Assert.Null((await withWeek.GetPlanStateAsync("old")).LastRunEndedAt);
                Assert.NotNull((await withWeek.GetPlanStateAsync("recent")).LastRunEndedAt);
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => new FileHomeostatStore(path, new FileStoreOptions { PlanStateRetention = TimeSpan.Zero }));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }
}
