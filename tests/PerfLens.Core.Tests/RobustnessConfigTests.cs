using PerfLens.Core.Configuration;
using PerfLens.Core.Utilities;

namespace PerfLens.Core.Tests;

public sealed class RobustnessConfigTests
{
    private const string PortalSpa = """
        name: Portal app
        target:
          baseUrl: https://app.example.com
          firstPartyHosts: ["*.suite.example", "https://login.example.com"]
        auth:
          type: Login
          failOnError: true
          captureSessionStorage: true
          signedOutUrlPatterns: ["(?i)signin\\.html"]
          login:
            url: https://login.example.com/signin.html
            steps:
              - { action: Fill, selector: "#user", value: u }
              - { action: Click, selector: "#go" }
              - { action: SelectOption, selector: "#dealer", value: North }
              - { action: Goto, value: /app/ }
              - { action: Fill, selector: "#user", value: u, when: "#user", whenTimeoutMs: 8000 }
              - { action: Hover, selector: "#menu", force: true, optional: true }
              - { action: WaitForHidden, selector: "text=Loading" }
        pages:
          - { name: Dashboard, path: /app/, waitForSelector: "#create", waitForHiddenSelector: "text=Loading", failIfUrlMatches: ["/sso"], thresholds: { readyMs: 5000 } }
        journeys:
          - name: Quote
            startPath: /app/
            waitForSelector: "#create"
            iterations: 2
            steps:
              - { action: Click, selector: "#create", name: Open form, measure: true, waitForSelector: "#part", maxMs: 3000 }
              - { action: Fill, selector: "#part", value: SKU-1001 }
              - { action: Press, selector: "#part", value: Tab, name: Item lookup, measure: true, waitForSelector: "#price", waitForHiddenSelector: ".spinner" }
        browser: { traceOnFailure: true, retryFailedIterations: 1 }
        notify:
          email:
            enabled: true
            to: ["a@example.com; b@example.com"]
            when: OnFailure
            attach: [html, md]
        """;

    [Fact]
    public void Parses_and_validates_portal_spa_config()
    {
        var c = ConfigLoader.FromYaml(PortalSpa);
        ConfigLoader.Validate(c);

        Assert.True(c.Auth.FailOnError);
        Assert.True(c.Auth.CaptureSessionStorage);
        Assert.Equal(7, c.Auth.Login!.Steps.Count);
        Assert.Equal(LoginAction.Goto, c.Auth.Login.Steps[3].Action);
        Assert.Equal("#user", c.Auth.Login.Steps[4].When);
        Assert.Equal(8000, c.Auth.Login.Steps[4].WhenTimeoutMs);
        Assert.True(c.Auth.Login.Steps[5].Force);
        Assert.True(c.Auth.Login.Steps[5].Optional);
        Assert.Equal("text=Loading", c.Pages[0].WaitForHiddenSelector);
        Assert.Equal(5000, c.Pages[0].Thresholds!.ReadyMs);
        var j = Assert.Single(c.Journeys);
        Assert.Equal(2, j.Iterations);
        Assert.True(j.Steps[0].Measure);
        Assert.Equal(3000, j.Steps[0].MaxMs);
        Assert.Equal(".spinner", j.Steps[2].WaitForHiddenSelector);
        Assert.True(c.Browser.TraceOnFailure);
        Assert.Equal(1, c.Browser.RetryFailedIterations);
        Assert.Equal(NotifyWhen.OnFailure, c.Notify.Email.When);
        Assert.Equal(2, c.Target.FirstPartyHosts.Count);
    }

    [Fact]
    public void Journeys_alone_are_something_to_measure()
    {
        var c = new PerfLensConfig { Target = { BaseUrl = "https://x.test" } };
        c.Journeys.Add(new JourneyConfig { Name = "J", StartPath = "/", Steps = { new JourneyStep { Action = LoginAction.Wait, Value = "10" } } });
        ConfigLoader.Validate(c);
    }

    [Theory]
    [InlineData("{ action: Click }", "Click requires 'selector'")]
    [InlineData("{ action: Goto }", "Goto requires 'value'")]
    [InlineData("{ action: SelectOption, selector: '#d' }", "SelectOption requires 'value'")]
    [InlineData("{ action: WaitForUrl, value: '([' }", "invalid regex")]
    [InlineData("{ action: Click, selector: '#a', measure: true }", "name is required for measured steps")]
    [InlineData("{ action: Click, selector: '#a', name: s, measure: true, maxMs: 0 }", "maxMs must be > 0")]
    public void Invalid_journey_steps_are_reported(string step, string expected)
    {
        var yaml = $$"""
            target: { baseUrl: https://x.test }
            journeys:
              - name: J
                steps:
                  - {{step}}
            """;
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Validate(ConfigLoader.FromYaml(yaml)));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Duplicate_journeys_bad_patterns_and_smtp_without_host_are_reported()
    {
        var yaml = """
            target: { baseUrl: https://x.test }
            auth: { signedOutUrlPatterns: ["(unclosed"] }
            journeys:
              - { name: J, steps: [ { action: Wait } ] }
              - { name: j, steps: [ { action: Wait } ] }
            notify: { email: { enabled: true, transport: Smtp, attach: [pdf] } }
            """;
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Validate(ConfigLoader.FromYaml(yaml)));
        Assert.Contains("Duplicate journey names", ex.Message);
        Assert.Contains("auth.signedOutUrlPatterns", ex.Message);
        Assert.Contains("smtp.host is required", ex.Message);
        Assert.Contains("from is required", ex.Message);
        Assert.Contains("unknown format 'pdf'", ex.Message);
    }

    [Theory]
    [InlineData("https://app.example.com/x", true)]
    [InlineData("https://api.suite.example/v1", true)]
    [InlineData("https://suite.example/", true)]
    [InlineData("https://login.example.com/signin.html", true)]
    [InlineData("http://login.example.com/signin.html", false)]
    [InlineData("https://evil-suite.example/", false)]
    [InlineData("https://cdn.other.com/a.js", false)]
    public void First_party_matching(string url, bool expected)
    {
        var hosts = new[] { "*.suite.example", "https://login.example.com" };
        Assert.Equal(expected, UrlUtils.IsFirstParty(url, "https://app.example.com", hosts));
    }
}
