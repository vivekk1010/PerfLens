using PerfLens.Core.Configuration;
using PerfLens.Core.Results;

namespace PerfLens.Load.Tests;

public sealed class CookieJarTests
{
    private static readonly List<CookieConfig> Jar =
    [
        new() { Name = "ASP.NET_SessionId", Value = "legacy", Domain = "service-dev.example.com", Path = "/" },
        new() { Name = "app_auth", Value = "app", Domain = ".apps.example.com", Path = "/" },
        new() { Name = "scoped", Value = "s", Domain = "api.apps.example.com", Path = "/v2" },
        new() { Name = "tracker", Value = "t", Domain = ".ads.other.com", Path = "/" },
    ];

    private static PerfLensConfig Config() => new()
    {
        Target = { BaseUrl = "https://ui.apps.example.com", FirstPartyHosts = { "*.apps.example.com", "service-dev.example.com" } },
    };

    [Fact]
    public void Sends_the_cookies_the_browser_would_send_to_a_first_party_api_host()
    {
        var req = LoadRequestFactory.Build(Config(), new ApiEndpointConfig { Url = "https://api.apps.example.com/v2/parts" },
            EndpointSource.Configured, sessionCookies: null, sessionCookieJar: Jar);

        Assert.Equal("app", req.Cookies["app_auth"]);
        Assert.Equal("s", req.Cookies["scoped"]);
        Assert.False(req.Cookies.ContainsKey("ASP.NET_SessionId"));
        Assert.False(req.Cookies.ContainsKey("tracker"));
    }

    [Fact]
    public void Path_scoped_cookies_stay_on_their_path_and_third_party_hosts_get_nothing()
    {
        var v1 = LoadRequestFactory.Build(Config(), new ApiEndpointConfig { Url = "https://api.apps.example.com/v1/parts" },
            EndpointSource.Configured, null, Jar);
        Assert.False(v1.Cookies.ContainsKey("scoped"));

        var third = LoadRequestFactory.Build(Config(), new ApiEndpointConfig { Url = "https://ads.other.com/pixel" },
            EndpointSource.Configured, null, Jar);
        Assert.Empty(third.Cookies);
    }

    [Fact]
    public void Discovery_accepts_first_party_hosts()
    {
        var config = Config();
        config.Api.MaxDiscoveredEndpoints = 5;
        var page = new PageResult
        {
            Name = "p",
            Iterations =
            {
                new PageIteration
                {
                    Success = true,
                    ApiCalls =
                    {
                        new ApiCall { Method = "GET", Url = "https://api.apps.example.com/v2/parts/1", Status = 200 },
                        new ApiCall { Method = "GET", Url = "https://ads.other.com/track", Status = 200 },
                    },
                },
            },
        };

        var selected = DiscoveredEndpointSelector.Select(config, [page]);

        var only = Assert.Single(selected);
        Assert.Equal("https://api.apps.example.com/v2/parts/1", only.Url);
    }
}
