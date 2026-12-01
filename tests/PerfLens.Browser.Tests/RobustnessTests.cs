using PerfLens.Core.Abstractions;
using PerfLens.Core.Configuration;

namespace PerfLens.Browser.Tests;

/// <summary>Multi-step logins, signed-out detection, sessionStorage, journeys, traces and retries.</summary>
[Collection(BrowserCollection.Name)]
public sealed class RobustnessTests(TestSite site) : IDisposable
{
    private readonly string _outputDirectory = Directory.CreateTempSubdirectory("perflens-robustness-tests-").FullName;
    private readonly RecordingProgress _progress = new();

    public void Dispose()
    {
        try { Directory.Delete(_outputDirectory, recursive: true); }
        catch (IOException) { }
    }

    private PerfLensConfig Config(params PageConfig[] pages) => new()
    {
        Target = new TargetConfig { BaseUrl = site.BaseUrl },
        Pages = pages.ToList(),
        Browser = new BrowserConfig { Iterations = 1, WarmupIterations = 0, SettleMs = 200, NavigationTimeoutMs = 8000, CaptureScreenshots = false },
    };

    private static LoginConfig DealerLogin(string password = TestSite.Password) => new()
    {
        Url = "/sso",
        TimeoutMs = 15000,
        Steps =
        {
            new LoginStep { Action = LoginAction.Fill, Selector = "#user", Value = TestSite.Username },
            new LoginStep { Action = LoginAction.Fill, Selector = "#pass", Value = password },
            new LoginStep { Action = LoginAction.Click, Selector = "#btnLogin" },
            // Only some sessions show a "terms" dialog: skipped quickly when absent.
            new LoginStep { Action = LoginAction.Click, Selector = "#acceptTerms", When = "#acceptTerms", WhenTimeoutMs = 300 },
            new LoginStep { Action = LoginAction.WaitForSelector, Selector = "#btnGo" },
            new LoginStep { Action = LoginAction.SelectOption, Selector = "#dealer", Value = "south" },
            new LoginStep { Action = LoginAction.Click, Selector = "#btnGo" },
            new LoginStep { Action = LoginAction.WaitForUrl, Value = "^(?!.*select-tenant).*/portal" },
            // Optional step that fails: logged and skipped.
            new LoginStep { Action = LoginAction.Click, Selector = "#doesNotExist", Optional = true, TimeoutMs = 300 },
        },
        SuccessSelector = "#portal",
    };

    private Task<BrowserRunOutput> RunAsync(PerfLensConfig config) =>
        new PlaywrightPageBenchmarkRunner().RunAsync(config, _outputDirectory, _progress, CancellationToken.None);

    [Fact]
    public async Task Login_with_dealer_selector_when_and_optional_steps_succeeds()
    {
        var config = Config(new PageConfig { Name = "Portal", Path = "/portal", WaitForSelector = "#portal" });
        config.Auth = new AuthConfig { Type = AuthType.Login, Login = DealerLogin(), SignedOutUrlPatterns = { "/sso$", "/login" } };

        var output = await RunAsync(config);

        Assert.Empty(output.Warnings);
        var it = Assert.Single(Assert.Single(output.Pages).Iterations);
        Assert.True(it.Success, it.Error);
        Assert.Contains(output.SessionCookieJar, c => c.Name == "dealer" && c.Value == "d2");
        Assert.Contains(output.SessionCookieJar, c => c.Name == TestSite.SessionCookie);
        Assert.Contains(_progress.Messages, m => m.Contains("skipped") && m.Contains("#acceptTerms"));
        Assert.Contains(_progress.Messages, m => m.Contains("optional step failed"));
    }

    [Fact]
    public async Task Hidden_menu_link_is_found_with_attached_when_and_clicked_with_dispatch()
    {
        var login = DealerLogin();
        login.SuccessSelector = "#ws";
        // Visible-only 'when' skips the hidden menu entry...
        login.Steps.Add(new LoginStep { Action = LoginAction.Click, Selector = "#menuCounter", When = "#menuCounter", WhenTimeoutMs = 300 });
        // ...attached 'when' finds it, and a dispatched click follows the link although it is hidden.
        login.Steps.Add(new LoginStep { Action = LoginAction.Click, Selector = "#menuCounter", When = "#menuCounter", WhenState = WhenState.Attached, WhenTimeoutMs = 2000, Dispatch = true });
        var config = Config(new PageConfig { Name = "Workspace", Path = "/workspace", WaitForSelector = "#ws" });
        config.Auth = new AuthConfig { Type = AuthType.Login, Login = login, FailOnError = true };

        var output = await RunAsync(config);

        Assert.Empty(output.Warnings);
        Assert.True(Assert.Single(Assert.Single(output.Pages).Iterations).Success);
        Assert.Contains(_progress.Messages, m => m.Contains("'#menuCounter' not visible"));
    }

    [Fact]
    public async Task Variables_captured_from_the_login_url_resolve_page_and_journey_paths()
    {
        var login = DealerLogin();
        login.CaptureFromUrl = @"/(?<area>portal)$";
        var config = Config(new PageConfig { Name = "Area", Path = "/{{area}}", WaitForSelector = "#portal" });
        config.Auth = new AuthConfig { Type = AuthType.Login, Login = login, FailOnError = true };
        config.Journeys.Add(new JourneyConfig
        {
            Name = "Go back", StartPath = "/workspace", WaitForSelector = "#ws",
            Steps = { new JourneyStep { Name = "Open area", Measure = true, Action = LoginAction.Goto, Value = "{{login.finalUrl}}", WaitForSelector = "#portal" } },
        });

        var output = await RunAsync(config);

        Assert.Empty(output.Warnings);
        var page = Assert.Single(output.Pages);
        Assert.EndsWith("/portal", page.Url);
        Assert.True(Assert.Single(page.Iterations).Success);
        Assert.True(Assert.Single(Assert.Single(output.Journeys).Iterations).Success);
        Assert.Contains(_progress.Messages, m => m.Contains("Captured {{area}} = portal"));
    }

    [Fact]
    public async Task Failed_login_with_failOnError_marks_pages_and_journeys_unavailable()
    {
        var config = Config(new PageConfig { Name = "Portal", Path = "/portal" });
        config.Auth = new AuthConfig { Type = AuthType.Login, Login = DealerLogin(password: "wrong"), FailOnError = true };
        config.Auth.Login!.TimeoutMs = 4000;
        config.Journeys.Add(new JourneyConfig { Name = "J", StartPath = "/workspace", Steps = { new JourneyStep { Action = LoginAction.Wait, Value = "1" } } });

        var output = await RunAsync(config);

        var page = Assert.Single(output.Pages);
        Assert.Empty(page.Iterations);
        Assert.Contains("Authentication failed", page.Error);
        Assert.Contains("Login failed at step", page.Error);
        var journey = Assert.Single(output.Journeys);
        Assert.Contains("Authentication failed", journey.Error);
        Assert.DoesNotContain("wrong", page.Error);
    }

    [Fact]
    public async Task Redirect_to_signed_out_url_fails_the_iteration_instead_of_measuring_login_page()
    {
        var config = Config(new PageConfig { Name = "Secure", Path = "/secure", FailIfUrlMatches = { "/login" } });

        var output = await RunAsync(config);

        var page = Assert.Single(output.Pages);
        var it = Assert.Single(page.Iterations);
        Assert.False(it.Success);
        Assert.Contains("signed-out URL", it.Error);
        Assert.NotNull(page.Error);
    }

    [Fact]
    public async Task SessionStorage_is_captured_at_login_and_restored_for_measurements()
    {
        PerfLensConfig Make(bool capture)
        {
            var config = Config(new PageConfig { Name = "SPA", Path = "/spa", WaitForSelector = "#create", WaitForHiddenSelector = "#loading" });
            if (!capture) config.Browser.NavigationTimeoutMs = 3000;
            config.Auth = new AuthConfig
            {
                Type = AuthType.Login,
                CaptureSessionStorage = capture,
                SignedOutUrlPatterns = { "/login$" },
                Login = new LoginConfig { Url = "/spa-login", Steps = { new LoginStep { Action = LoginAction.WaitForSelector, Selector = "#ok" } } },
            };
            return config;
        }

        var with = await RunAsync(Make(capture: true));
        var good = Assert.Single(Assert.Single(with.Pages).Iterations);
        Assert.True(good.Success, good.Error);
        Assert.True(good.WallClockMs >= 200, $"ready should wait for the spinner: {good.WallClockMs}");

        var without = await RunAsync(Make(capture: false));
        var bad = Assert.Single(Assert.Single(without.Pages).Iterations);
        Assert.False(bad.Success);
        Assert.Contains("signed-out URL", bad.Error);
    }

    [Fact]
    public async Task Journey_times_measured_steps_and_attributes_api_calls()
    {
        var config = Config();
        config.Journeys.Add(new JourneyConfig
        {
            Name = "Price lookup",
            StartPath = "/workspace",
            WaitForSelector = "#ws",
            Iterations = 2,
            Steps =
            {
                new JourneyStep { Action = LoginAction.Type, Selector = "#part", Value = "SKU-1001", DelayMs = 5 },
                new JourneyStep { Name = "Look up price", Measure = true, Action = LoginAction.Click, Selector = "#lookup", WaitForSelector = "#priceValue",
                    WaitForFunction = "document.getElementById('priceValue')?.textContent === '12.5'" },
                new JourneyStep { Action = LoginAction.Click, Selector = "#optionalBanner", When = "#optionalBanner", WhenTimeoutMs = 100 },
            },
        });

        var output = await RunAsync(config);

        var journey = Assert.Single(output.Journeys);
        Assert.Null(journey.Error);
        Assert.Equal(2, journey.Iterations.Count);
        foreach (var it in journey.Iterations)
        {
            Assert.True(it.Success, it.Error);
            Assert.True(it.StartMs > 0);
            var step = Assert.Single(it.Steps);
            Assert.Equal("Look up price", step.Name);
            Assert.True(step.DurationMs >= 280, $"step should include the 300 ms API: {step.DurationMs}");
            var call = Assert.Single(step.ApiCalls);
            Assert.Contains("/api/slow-price", call.Url);
            Assert.Equal(200, call.Status);
        }
    }

    [Fact]
    public async Task Journey_failure_records_the_step_and_saves_a_trace()
    {
        var config = Config();
        config.Browser.TraceOnFailure = true;
        config.Journeys.Add(new JourneyConfig
        {
            Name = "Broken",
            StartPath = "/workspace",
            Steps = { new JourneyStep { Name = "Click missing", Measure = true, Action = LoginAction.Click, Selector = "#nope", TimeoutMs = 500 } },
        });

        var output = await RunAsync(config);

        var journey = Assert.Single(output.Journeys);
        var it = Assert.Single(journey.Iterations);
        Assert.False(it.Success);
        Assert.Equal("Click missing", it.FailedStep);
        Assert.NotNull(journey.Error);
        Assert.NotNull(it.TracePath);
        Assert.True(File.Exists(Path.Combine(_outputDirectory, it.TracePath!)), it.TracePath);
    }

    [Fact]
    public async Task Failed_iteration_is_retried_and_traces_are_kept_only_for_failures()
    {
        TestSite.ResetFlaky();
        var config = Config(new PageConfig { Name = "Flaky", Path = "/flaky", WaitForSelector = "#ok" });
        config.Browser.RetryFailedIterations = 1;
        config.Browser.TraceOnFailure = true;

        var output = await RunAsync(config);

        var it = Assert.Single(Assert.Single(output.Pages).Iterations);
        Assert.True(it.Success, it.Error);
        Assert.Equal(1, it.Retries);
        Assert.Null(it.TracePath);
        Assert.Contains(_progress.Messages, m => m.Contains("retrying") && m.Contains("HTTP 500"));
    }

    [Fact]
    public async Task First_party_hosts_are_not_counted_as_third_party()
    {
        var config = Config(new PageConfig { Name = "A", Path = "/a" });
        var output = await RunAsync(config);
        Assert.Equal(0, Assert.Single(Assert.Single(output.Pages).Iterations).Resources.ThirdPartyRequests);

        // Measure through "localhost" while BaseUrl stays 127.0.0.1: everything is cross-origin unless listed.
        var port = new Uri(site.BaseUrl).Port;
        var cross = Config(new PageConfig { Name = "A", Path = $"http://localhost:{port}/a" });
        var crossOut = await RunAsync(cross);
        Assert.True(Assert.Single(Assert.Single(crossOut.Pages).Iterations).Resources.ThirdPartyRequests > 0);

        var listed = Config(new PageConfig { Name = "A", Path = $"http://localhost:{port}/a" });
        listed.Target.FirstPartyHosts.Add("localhost");
        var listedOut = await RunAsync(listed);
        Assert.Equal(0, Assert.Single(Assert.Single(listedOut.Pages).Iterations).Resources.ThirdPartyRequests);
    }
}
