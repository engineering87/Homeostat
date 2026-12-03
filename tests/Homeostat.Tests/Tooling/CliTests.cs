using System.Net;
using System.Text.Json;
using Homeostat.Cli;
using Homeostat.Signals;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

public class CliTests
{
    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddHomeostat(h => h
            .Configure(o => { o.DryRun = false; o.ApplicationName = "weather-api"; })
            .AddCondition("feed-down", c => c.ForSource("alert:feed").Heal(p => p
                .With("failover", _ => { }).RequireApproval(TimeSpan.FromMinutes(5))
                .UseVerifier<BuiltInActionTests.AlwaysHealed>())));
        var app = builder.Build();
        app.MapHomeostatStatus(allowAnonymous: true);
        app.MapHomeostatControl(allowAnonymous: true);
        app.MapHomeostatAlerts(allowAnonymous: true);
        await app.StartAsync();
        return app;
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(WebApplication app, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await HomeostatCli.InvokeAsync([.. args, "--url", app.Urls.First()], output, error,
            new HttpClientHandler { UseProxy = false });
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Cli_reads_status_sends_signals_and_answers_approvals()
    {
        await using var app = await StartAsync();

        var (code, output, _) = await RunAsync(app, "status");
        Assert.Equal(0, code);
        Assert.Contains("weather-api on ", output);
        Assert.Contains("feed-down", output);

        (code, output, _) = await RunAsync(app, "signal", "feed", "Unhealthy", "-m", "provider timeout");
        Assert.Equal(0, code);
        Assert.Contains("accepted", output);

        var approvals = app.Services.GetRequiredService<IHomeostatApprovals>();
        await PollyControlTests.WaitUntilAsync(() => approvals.GetPending().Count == 1);
        var id = approvals.GetPending()[0].Id;

        (code, output, _) = await RunAsync(app, "status", "--fail-on-active");
        Assert.Equal(HomeostatCli.ActiveConditions, code);
        Assert.Contains(id, output);
        Assert.Contains("homeostat approve <id>", output);

        (code, _, _) = await RunAsync(app, "approve", id);
        Assert.Equal(0, code);
        Assert.Empty(approvals.GetPending());

        (code, _, var error) = await RunAsync(app, "approve", id);
        Assert.Equal(HomeostatCli.Failed, code);
        Assert.Contains("Not found", error);
    }

    [Fact]
    public async Task Cli_reads_fail_below_with_a_dot_whatever_the_culture()
    {
        // A culture with a comma as the decimal separator (it-IT, de-DE, fr-FR...), built by hand so the test also runs
        // with invariant globalization.
        var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        comma.NumberFormat.NumberGroupSeparator = ".";
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = comma;
        try
        {
            await using var app = await StartAsync();

            var (code, _, error) = await RunAsync(app, "coverage", "--fail-below", "0.8");
            Assert.DoesNotContain("--fail-below", error);
            Assert.Contains(code, new[] { 0, HomeostatCli.LowCoverage });

            (code, _, error) = await RunAsync(app, "coverage", "--fail-below", "0,8");
            Assert.Contains("decimal separator", error);
            Assert.NotEqual(0, code);
            Assert.NotEqual(HomeostatCli.LowCoverage, code);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Cli_pauses_resumes_and_flips_switches()
    {
        await using var app = await StartAsync();
        var control = app.Services.GetRequiredService<IHomeostatControl>();
        var switches = app.Services.GetRequiredService<IHomeostatSwitches>();

        Assert.Equal(0, (await RunAsync(app, "pause", "--for", "30m")).Code);
        Assert.True(control.IsPaused);
        Assert.Equal(0, (await RunAsync(app, "resume")).Code);
        Assert.False(control.IsPaused);

        Assert.Equal(0, (await RunAsync(app, "switch", "on", "circuit:forecast:isolated")).Code);
        Assert.True(switches.IsOn("circuit:forecast:isolated"));
        Assert.Equal(0, (await RunAsync(app, "switch", "off", "circuit:forecast:isolated")).Code);
        Assert.False(switches.IsOn("circuit:forecast:isolated"));

        var (code, _, error) = await RunAsync(app, "pause", "--for", "soon");
        Assert.Equal(HomeostatCli.Failed, code);
        Assert.Contains("not a positive duration", error);
    }

    [Fact]
    public async Task Cli_explains_missing_address_and_wrong_prefix()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(HomeostatCli.Failed, await HomeostatCli.InvokeAsync(["status", "--url", "not a url"], output, error));
        Assert.Contains("--url", error.ToString());

        await using var app = await StartAsync();
        var (code, _, message) = await RunAsync(app, "status", "--prefix", "/ops");
        Assert.Equal(HomeostatCli.Failed, code);
        Assert.Contains("prefix", message);
    }

    [Fact]
    public async Task Cli_keeps_the_path_of_the_url_and_never_leaves_the_server()
    {
        var handler = new RecordingHandler();
        var output = new StringWriter();
        var error = new StringWriter();

        await HomeostatCli.InvokeAsync(["resume", "--url", "https://gateway.internal/weather-api", "--token", "t0k"], output, error, handler);
        Assert.Equal("https://gateway.internal/weather-api/homeostat/resume", handler.Requests.Single().AbsoluteUri);

        Assert.Equal(HomeostatCli.Failed, await HomeostatCli.InvokeAsync(["resume", "--url", "https://gateway.internal", "--prefix", "https://evil.example"], output, error, handler));
        Assert.Equal(HomeostatCli.Failed, await HomeostatCli.InvokeAsync(["pause", "--for", "99999999d", "--url", "https://gateway.internal"], output, error, handler));
        Assert.Single(handler.Requests);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("homeostat-cli", request.Headers.GetValues("X-Requested-With").Single());
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        }
    }

    [Theory]
    [InlineData("30m", "00:30:00")]
    [InlineData("2h", "02:00:00")]
    [InlineData("1d", "1.00:00:00")]
    [InlineData("00:45:00", "00:45:00")]
    public void Durations_are_converted_for_the_pause_endpoint(string input, string expected)
        => Assert.Equal(expected, Durations.ToHms(input));

    [Theory]
    [InlineData("The Homeostat store did not answer in time; the change may still be applied. Check GET /status before trying again.")]
    [InlineData("The Homeostat store is unavailable; nothing was changed (GET /status shows the error).")]
    public async Task The_cli_shows_the_detail_of_a_problem_answer_and_fails(string detail)
    {
        var body = JsonSerializer.Serialize(new { type = "https://tools.ietf.org/html/rfc9110#section-15.6.4", title = "Service Unavailable", status = 503, detail });
        using var handler = new FixedHandler(HttpStatusCode.ServiceUnavailable, body, "application/problem+json");
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await HomeostatCli.InvokeAsync(["approve", "abc", "--url", "https://weather-api.internal"], output, error, handler);

        Assert.Equal(HomeostatCli.Failed, code);
        Assert.Contains("503", error.ToString());
        Assert.Contains(detail, error.ToString());
    }

    [Fact]
    public void The_cli_reads_problem_details_strings_and_ignores_other_bodies()
    {
        Assert.Equal("was not made", Client.Detail("""{"title":"Service Unavailable","detail":"was not made"}"""));
        Assert.Equal("Service Unavailable", Client.Detail("""{"title":"Service Unavailable"}"""));
        Assert.Equal("'for' must be positive.", Client.Detail("\"'for' must be positive.\""));
        Assert.Equal("a b", Client.Detail("\"a\\rb\""));   // control characters never reach the terminal
        Assert.Null(Client.Detail(string.Empty));
        Assert.Null(Client.Detail("<html>Bad gateway</html>"));
        Assert.Equal(503, Client.Detail(JsonSerializer.Serialize(new string('x', 2000)))!.Length);
    }

    private sealed class FixedHandler(HttpStatusCode status, string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType),
            });
    }
}
