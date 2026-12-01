using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PerfLens.Browser.Tests;

/// <summary>Tiny Kestrel site on a dynamic loopback port used by the browser tests.</summary>
public sealed class TestSite : IAsyncLifetime
{
    public const string SessionCookie = "perflens_session";
    public const string Username = "alice";
    public const string Password = "s3cret-pw";

    // 1x1 transparent PNG.
    private static readonly byte[] Pixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private WebApplication? _app;
    private static int _flakyCount;

    /// <summary>Makes the next /flaky request fail (odd count) and the one after succeed.</summary>
    public static void ResetFlaky() => Interlocked.Exchange(ref _flakyCount, 0);

    public string BaseUrl { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.MapGet("/", () => Html("Home", """
            <h1>Home</h1>
            <a href="/a">Page A</a>
            <a href="/b#section">Page B</a>
            <a href="/missing">Missing</a>
            <a href="/logout">Log out</a>
            <a href="https://external.example.invalid/page">External</a>
            <a href="mailto:someone@example.com">Mail</a>
            <a href="/files/report.pdf">Report</a>
            """));

        app.MapGet("/a", () => Html("Page A", """
            <link rel="stylesheet" href="/static/site.css">
            <script src="/static/app.js"></script>
            <h1 class="title">Page A</h1>
            <img id="hero" src="/static/pixel.png" width="200" height="100">
            <script>fetch('/api/data').then(r => r.json()).then(d => { document.title = 'A ' + d.items.length; });</script>
            """));

        app.MapGet("/b", () => Html("Page B", """
            <h1>Page B</h1>
            <p id="section">Busy page</p>
            <script>
              console.error('boom from page b');
              addEventListener('load', () => setTimeout(() => { const end = performance.now() + 200; while (performance.now() < end) {} }, 100));
            </script>
            """));

        app.MapGet("/logout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(SessionCookie);
            return Html("Logged out", "<p>bye</p>");
        });

        app.MapGet("/login", () => Html("Login", """
            <form method="post" action="/login">
              <input id="username" name="username">
              <input id="password" name="password" type="password">
              <button id="submit" type="submit">Sign in</button>
            </form>
            """));

        app.MapPost("/login", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (form["username"] == Username && form["password"] == Password)
            {
                ctx.Response.Cookies.Append(SessionCookie, "token-123", new CookieOptions { Path = "/", HttpOnly = true });
                return Results.Redirect("/secure");
            }
            return Results.Redirect("/login?error=1");
        });

        app.MapGet("/secure", (HttpContext ctx) =>
            ctx.Request.Cookies.ContainsKey(SessionCookie)
                ? Html("Secure", "<h1 id=\"welcome\">Welcome back</h1>")
                : Results.Redirect("/login"));

        app.MapGet("/api/data", () => Results.Json(new { items = new[] { 1, 2, 3 } }));

        // ---- Portal-like flows: sign-in → tenant selector → app with sessionStorage token, spinner and slow API ----
        app.MapGet("/sso", () => Html("Sign in", """
            <form method="post" action="/sso">
              <input id="user" name="user"><input id="pass" name="pass" type="password">
              <button id="btnLogin" type="submit">Sign in</button>
            </form>
            """));
        app.MapPost("/sso", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (form["user"] != Username || form["pass"] != Password) return Html("Sign in", "<p id=\"err\">Invalid Login</p>");
            ctx.Response.Cookies.Append(SessionCookie, "token-123", new CookieOptions { Path = "/", HttpOnly = true });
            return Results.Redirect("/select-tenant");
        });
        app.MapGet("/select-tenant", () => Html("Select dealer", """
            <form method="get" action="/go">
              <select id="dealer" name="dealer"><option value="d1">Tenant A North</option><option value="d2">Tenant B South</option></select>
              <button id="btnGo" type="submit">Go!</button>
            </form>
            """));
        app.MapGet("/go", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Append("dealer", ctx.Request.Query["dealer"].ToString(), new CookieOptions { Path = "/" });
            return Results.Redirect("/portal");
        });
        app.MapGet("/portal", (HttpContext ctx) => Html("Portal",
            $"<h1 id=\"portal\">Portal</h1><p id=\"dealerName\">{ctx.Request.Cookies["dealer"]}</p>" +
            "<ul><li id=\"menuParts\">Parts<ul style=\"display:none\"><li><a id=\"menuCounter\" href=\"/workspace\">Counter</a></li></ul></li></ul>"));

        // Stores an app token in sessionStorage (like an SPA that keeps its token per tab).
        app.MapGet("/spa-login", () => Html("SPA login", """
            <script>sessionStorage.setItem('app_token', 'tab-token-1');</script><p id="ok">token stored</p>
            """));
        // Without the sessionStorage token it bounces to /login (a signed-out URL).
        app.MapGet("/spa", () => Html("SPA", """
            <script>if (sessionStorage.getItem('app_token') !== 'tab-token-1') location.replace('/login');</script>
            <div id="loading">Loading</div><button id="create" style="display:none">Create New</button>
            <script>setTimeout(() => { document.getElementById('loading').remove(); document.getElementById('create').style.display = ''; }, 250);</script>
            """));
        app.MapGet("/workspace", () => Html("Workspace", """
            <h1 id="ws">Workspace</h1>
            <input id="part"><button id="lookup">Look up</button><div id="price"></div>
            <script>
              document.getElementById('lookup').addEventListener('click', async () => {
                const r = await fetch('/api/slow-price?part=' + encodeURIComponent(document.getElementById('part').value));
                const d = await r.json();
                document.getElementById('price').innerHTML = '<span id="priceValue">' + d.price + '</span>';
              });
            </script>
            """));
        app.MapGet("/api/slow-price", async (HttpContext ctx) =>
        {
            await Task.Delay(300);
            return Results.Json(new { part = ctx.Request.Query["part"].ToString(), price = 12.5 });
        });

        // Fails every odd request with 500 (for retry tests).
        app.MapGet("/flaky", () => Interlocked.Increment(ref _flakyCount) % 2 == 1
            ? Results.Content("<!doctype html><title>err</title>oops", "text/html", statusCode: 500)
            : Html("Flaky", "<h1 id=\"ok\">ok</h1>"));

        app.MapGet("/static/site.css", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Text("body { font-family: sans-serif; } .title { color: #333; }", "text/css");
        });
        app.MapGet("/static/app.js", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Text("window.appLoaded = true;", "application/javascript");
        });
        app.MapGet("/static/pixel.png", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Bytes(Pixel, "image/png");
        });

        await app.StartAsync();
        BaseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _app = app;
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    private static IResult Html(string title, string body) =>
        Results.Content($"<!doctype html><html><head><meta charset=\"utf-8\"><title>{title}</title></head><body>{body}</body></html>", "text/html; charset=utf-8");
}

[CollectionDefinition(Name)]
public sealed class BrowserCollection : ICollectionFixture<TestSite>
{
    public const string Name = "browser";
}
