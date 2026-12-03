using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Homeostat.Cli;
using Homeostat.Signals;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>
/// The status and control endpoints, and the Teams commands, when the store fails or times out or the client goes away;
/// names that need escaping, and signal values JSON cannot write as numbers.
/// </summary>
public class ControlEndpointTests
{
    private static async Task<(WebApplication App, HttpClient Client)> StartWebAsync(
        ScriptedControlStore store, Action<HomeostatBuilder>? configure = null, CollectingLoggerProvider? logs = null, Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.Services.AddHomeostat(h =>
        {
            h.Configure(o => o.DryRun = false).UseStore(_ => store);
            configure?.Invoke(h);
        });
        var app = builder.Build();
        app.MapHomeostatStatus(allowAnonymous: true);
        app.MapHomeostatControl(allowAnonymous: true);
        map?.Invoke(app);
        await app.StartAsync();
        var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Add("X-Requested-With", "tests");
        return (app, client);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient client, string path)
    {
        using var response = await client.PostAsync(path, null);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    // ---------------------------------------------------------------- a store that fails or times out, a client that goes away

    [Fact]
    public async Task A_store_timeout_answers_that_the_change_may_still_apply_and_a_failure_that_nothing_changed()
    {
        var store = new ScriptedControlStore();
        var (app, client) = await StartWebAsync(store, h => h.AddCondition("feed/eu", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }))));
        await using var _ = app;
        using var __ = client;

        store.Fail = new TimeoutException("redis-01.internal:6379 timed out");

        // A turn-on (or a resume) that times out is decided again in the safe direction (S4): it was not made.
        var (status, body) = await PostAsync(client, "/homeostat/switches/serve-cached/on");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("was not made", body);
        Assert.False(body.Contains("redis-01", StringComparison.Ordinal));

        // The release of a hold that times out may still be applied by the store.
        store.FailPlanState = true;
        (status, body) = await PostAsync(client, $"/homeostat/conditions/{Uri.EscapeDataString("feed/eu")}/release");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("may still be applied", body);
        Assert.False(body.Contains("redis-01", StringComparison.Ordinal));

        store.Fail = new InvalidOperationException("connection refused by redis-01.internal");
        (status, body) = await PostAsync(client, "/homeostat/switches/serve-cached/on");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("nothing was changed", body);
        Assert.False(body.Contains("redis-01", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_reports_the_store_error_without_its_message()
    {
        var store = new ScriptedControlStore();
        var logs = new CollectingLoggerProvider();
        var (app, client) = await StartWebAsync(store, logs: logs);
        await using var _ = app;
        using var __ = client;

        store.Fail = new InvalidOperationException("connection refused by redis-01.internal");
        using var response = await client.GetAsync("/homeostat/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("storeError").GetString()!;

        Assert.Contains(nameof(InvalidOperationException), error);
        Assert.False(error.Contains("redis-01", StringComparison.Ordinal));
        lock (logs.Entries)
        {
            Assert.Contains(logs.Entries, e => e.Exception?.Message.Contains("redis-01", StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public async Task Names_with_a_slash_reach_the_switch_and_condition_they_name()
    {
        var store = new ScriptedControlStore();
        var (app, client) = await StartWebAsync(store, h => h.AddCondition("feed/eu", c => c.ForSource("feed").Heal(p => p.With("renew", _ => { }))));
        await using var _ = app;
        using var __ = client;
        var switches = app.Services.GetRequiredService<IHomeostatSwitches>();

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, $"/homeostat/switches/{Uri.EscapeDataString("shed/maps")}/on")).Status);
        Assert.True(switches.IsOn("shed/maps"));
        Assert.False(switches.IsOn("shed%2Fmaps"));
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, "/homeostat/switches/shed%2fmaps/off")).Status);
        Assert.False(switches.IsOn("shed/maps"));

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, $"/homeostat/conditions/{Uri.EscapeDataString("feed/eu")}/release")).Status);

        // Condition names have no length limit (unlike switch names): a long one is looked up, not refused; control
        // characters are refused.
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, $"/homeostat/conditions/{new string('x', 201)}/release")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "/homeostat/conditions/feed%01eu/release")).Status);
    }

    [Fact]
    public async Task A_client_that_disconnects_does_not_cut_a_change_short_nor_raise_an_unhandled_error()
    {
        var store = new ScriptedControlStore();
        var logs = new CollectingLoggerProvider();
        var (app, client) = await StartWebAsync(store, logs: logs);
        await using var _ = app;
        using var __ = client;

        store.HoldSwitchWrites = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var gone = new CancellationTokenSource())
        {
            var request = client.PostAsync("/homeostat/switches/serve-cached/on", null, gone.Token);
            await PollyControlTests.WaitUntilAsync(() => store.WriteStarted);
            await gone.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        await Task.Delay(200);   // the server notices the disconnect
        store.HoldSwitchWrites.SetResult();

        // The change was made with no request token, so it completes.
        Assert.False(store.LastSwitchToken.CanBeCanceled);
        var switches = app.Services.GetRequiredService<IHomeostatSwitches>();
        await PollyControlTests.WaitUntilAsync(() => switches.IsOn("serve-cached"));

        await Task.Delay(200);
        lock (logs.Entries)
        {
            Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        }
    }

    // ---------------------------------------------------------------- status with a non-finite signal value

    [Fact]
    public async Task A_pending_approval_whose_signal_value_is_NaN_is_shown_by_the_status_history_and_cli()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddHomeostat(h => h
            .Configure(o => { o.DryRun = false; o.ApplicationName = "weather-api"; })
            .AddCondition("feed-down", c => c.ForSource("feed").Heal(p => p
                .With("failover", _ => { }).RequireApproval(TimeSpan.FromMinutes(5))
                .UseVerifier<BuiltInActionTests.AlwaysHealed>())));
        await using var app = builder.Build();
        app.MapHomeostatStatus(allowAnonymous: true);
        app.MapHomeostatControl(allowAnonymous: true);
        await app.StartAsync();

        var approvals = app.Services.GetRequiredService<IHomeostatApprovals>();
        app.Services.GetRequiredService<ISignalPublisher>().TryPublish("feed", SignalSeverity.Unhealthy, "no data", double.NaN);
        await PollyControlTests.WaitUntilAsync(() => approvals.GetPending().Count == 1);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.First()) };
        using var status = await client.GetAsync("/homeostat/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var approval = Assert.Single(JsonDocument.Parse(await status.Content.ReadAsStringAsync()).RootElement.GetProperty("pendingApprovals").EnumerateArray());
        Assert.Equal("NaN", approval.GetProperty("triggeringSignal").GetProperty("value").GetString());

        using var history = await client.GetAsync("/homeostat/history");
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);

        var output = new StringWriter();
        var error = new StringWriter();
        var code = await HomeostatCli.InvokeAsync(["status", "--url", app.Urls.First()], output, error, new HttpClientHandler { UseProxy = false });
        Assert.True(code == HomeostatCli.Ok, error.ToString());
        Assert.Contains(approvals.GetPending()[0].Id, output.ToString());
    }

    // ---------------------------------------------------------------- Teams: a message that timed out

    private static readonly string TeamsToken = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    private static HttpRequestMessage TeamsRequest(string text, string id)
    {
        var body = JsonSerializer.Serialize(new
        {
            type = "message",
            id,
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            text = $"<at>Homeostat</at>&nbsp;{text}\n",
            from = new { id = "29:1", name = "Ana", aadObjectId = "ops" },
        });
        var bytes = Encoding.UTF8.GetBytes(body);
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(TeamsToken), bytes));
        var request = new HttpRequestMessage(HttpMethod.Post, "/homeostat/teams/messages") { Content = new ByteArrayContent(bytes) };
        request.Headers.TryAddWithoutValidation("Authorization", $"HMAC {signature}");
        return request;
    }

    private static async Task<string> TeamsReplyAsync(HttpClient client, HttpRequestMessage request)
    {
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("text").GetString()!;
    }

    [Fact]
    public async Task Teams_keeps_a_timed_out_message_as_handled_and_lets_a_failed_one_be_sent_again()
    {
        var store = new ScriptedControlStore();
        var (app, client) = await StartWebAsync(store, map: a => a.MapHomeostatTeamsCommands(o =>
        {
            o.SecurityToken = TeamsToken;
            o.AllowedUserIds.Add("ops");
        }));
        await using var _ = app;
        using var __ = client;

        // A timeout: the command may still be carried out, so a replay of the same message is not run again.
        store.Fail = new TimeoutException();
        Assert.Contains("may still be carried out", await TeamsReplyAsync(client, TeamsRequest("approve a1", "m-1")));
        store.Fail = null;
        Assert.Contains("already handled", await TeamsReplyAsync(client, TeamsRequest("approve a1", "m-1")));

        // A failure: nothing changed, so the same message can be sent again.
        store.Fail = new InvalidOperationException();
        Assert.Contains("nothing was changed", await TeamsReplyAsync(client, TeamsRequest("approve a2", "m-2")));
        store.Fail = null;
        Assert.Contains("not pending", await TeamsReplyAsync(client, TeamsRequest("approve a2", "m-2")));
    }

    // ---------------------------------------------------------------- helpers

    private sealed class CollectingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Category, string Message, Exception? Exception)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CollectingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries)
                {
                    owner.Entries.Add((logLevel, category, formatter(state, exception), exception));
                }
            }
        }
    }
}
