using System.Reflection;
using Homeostat.Coordination;
using Homeostat.Persistence;
using Homeostat.Redis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Homeostat.Tests;

/// <summary>
/// The Redis store and coordinator: an unreadable pause record fails closed, a connection that cannot be made is not
/// resolved again on every call, a lease whose reply was lost is released, and the store keeps a client of its own.
/// </summary>
public class RedisStoreTests
{
    [Fact]
    public async Task An_unreadable_Redis_pause_record_counts_as_a_pause()
    {
        using var redis = RedisFixture.Connect();
        var prefix = RedisFixture.Prefix();
        var store = new RedisHomeostatStore(redis, Options.Create(new RedisStoreOptions { KeyPrefix = prefix }), Options.Create(new HomeostatOptions()));

        await redis.GetDatabase().StringSetAsync($"{prefix}{{control}}:pause", "{ not json");
        var pause = (await store.GetControlStateAsync()).Pause;
        Assert.NotNull(pause);
        Assert.Null(pause!.Until);
        Assert.Contains("unreadable", pause.By!);

        // A person resumes on purpose: the record is replaced.
        Assert.True(await store.TrySetPauseAsync(null, DateTimeOffset.UtcNow));
        Assert.Null((await store.GetControlStateAsync()).Pause);
    }

    [Fact]
    public async Task A_failed_Redis_connection_is_not_resolved_again_on_every_call()
    {
        var resolutions = 0;
        IConnectionMultiplexer Resolve()
        {
            Interlocked.Increment(ref resolutions);
            throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "unreachable");
        }

        var options = Options.Create(new RedisStoreOptions());
        var store = new RedisHomeostatStore(Resolve, options, Options.Create(new HomeostatOptions()));
        var coordinator = new RedisCoordinator(Resolve, options, NullLogger<RedisCoordinator>.Instance);

        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await store.GetControlStateAsync());
            await Assert.ThrowsAnyAsync<Exception>(async () => await coordinator.TryAcquireAsync("plan:feed-down", TimeSpan.FromMinutes(1)));
        }

        Assert.Equal(2, Volatile.Read(ref resolutions));   // once for the store, once for the coordinator
    }

    [Fact]
    public async Task A_lease_whose_acquisition_timed_out_after_Redis_applied_it_is_released()
    {
        using var redis = RedisFixture.Connect();
        var prefix = RedisFixture.Prefix();

        // Redis applies SET NX, but the reply is lost (a client-side timeout).
        var connection = LostReplies.Wrap(redis);
        var coordinator = new RedisCoordinator(connection, Options.Create(new RedisStoreOptions { KeyPrefix = prefix }), NullLogger<RedisCoordinator>.Instance);
        await Assert.ThrowsAsync<TimeoutException>(async () => await coordinator.TryAcquireAsync("plan:feed-down", TimeSpan.FromMinutes(1)));

        // Released with the acquisition's token: nobody holds the lease, so the plan can run.
        Assert.False(await redis.GetDatabase().KeyExistsAsync($"{prefix}lease:plan:feed-down"));
        await using var lease = await coordinator.TryAcquireAsync("plan:feed-down", TimeSpan.FromMinutes(1));
        Assert.NotNull(lease);
    }

    /// <summary>A connection whose first <c>SET</c> reaches Redis but whose reply never arrives.</summary>
    public class LostReplies : System.Reflection.DispatchProxy
    {
        private object _target = null!;
        private int[] _lost = [0];   // shared by the connection and its databases

        public static IConnectionMultiplexer Wrap(IConnectionMultiplexer connection)
        {
            var proxy = Create<IConnectionMultiplexer, LostReplies>();
            ((LostReplies)(object)proxy)._target = connection;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_target, args);
            if (result is IDatabase database)
            {
                var proxy = Create<IDatabase, LostReplies>();
                ((LostReplies)(object)proxy)._target = database;
                ((LostReplies)(object)proxy)._lost = _lost;
                return proxy;
            }

            if (targetMethod.Name == nameof(IDatabase.StringSetAsync) && result is Task<bool> set && Interlocked.Exchange(ref _lost[0], 1) == 0)
            {
                return set.ContinueWith<bool>(_ => throw new TimeoutException("reply lost"), TaskScheduler.Default);
            }

            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UseRedis_with_a_connection_string_keeps_the_control_state_off_the_application_client(bool applicationClientFirst)
    {
        var connection = RedisFixture.Require();
        using var real = ConnectionMultiplexer.Connect(connection);
        var application = CountingConnection.Wrap(real);

        var services = new ServiceCollection().AddLogging();
        if (applicationClientFirst)
        {
            services.AddSingleton(application);
        }

        services.AddHomeostat(h => h.UseRedis(connection, o => o.KeyPrefix = RedisFixture.Prefix()));
        if (!applicationClientFirst)
        {
            services.AddSingleton(application);
        }

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IHomeostatStore>();
        Assert.True(await store.SetPauseAsync(new PauseState { At = DateTimeOffset.UtcNow, By = "on-call" }));
        Assert.Equal("on-call", (await store.GetControlStateAsync()).Pause?.By);
        var lease = await provider.GetRequiredService<IHomeostatCoordinator>().TryAcquireAsync("plan:feed-down", TimeSpan.FromSeconds(5));
        Assert.NotNull(lease);
        await lease!.DisposeAsync();

        // The application's client is still the registered one (AddRedisSignals pings it), but carried nothing of Homeostat's.
        Assert.Same(application, provider.GetRequiredService<IConnectionMultiplexer>());
        Assert.Equal(0, ((CountingConnection)(object)application).Uses);
    }

    [Fact]
    public async Task UseRedis_with_a_connection_string_registers_its_client_when_the_application_has_none()
    {
        var connection = RedisFixture.Require();
        var services = new ServiceCollection().AddLogging();
        services.AddHomeostat(h => h.UseRedis(connection, o => o.KeyPrefix = RedisFixture.Prefix()));
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<IHomeostatStore>();
        Assert.Null((await store.GetControlStateAsync()).Pause);
        var registered = provider.GetRequiredService<IConnectionMultiplexer>();
        Assert.True(registered.IsConnected);
    }

    /// <summary>A connection that counts the calls made through it.</summary>
    public class CountingConnection : DispatchProxy
    {
        private object _target = null!;
        private int _uses;

        public int Uses => Volatile.Read(ref _uses);

        public static IConnectionMultiplexer Wrap(IConnectionMultiplexer connection)
        {
            var proxy = Create<IConnectionMultiplexer, CountingConnection>();
            ((CountingConnection)(object)proxy)._target = connection;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is not nameof(IDisposable.Dispose) and not nameof(IAsyncDisposable.DisposeAsync))
            {
                Interlocked.Increment(ref _uses);
            }

            return targetMethod.Invoke(_target, args);
        }
    }
}
