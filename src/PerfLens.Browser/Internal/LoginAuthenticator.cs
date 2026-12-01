using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PerfLens.Core.Abstractions;
using PerfLens.Core.Configuration;
using PerfLens.Core.Utilities;

namespace PerfLens.Browser.Internal;

/// <summary>Outcome of a scripted login: storage state on success, otherwise the reason it failed.</summary>
internal sealed record LoginOutcome(string? StorageState, Dictionary<string, Dictionary<string, string>> SessionStorage, string? Error,
    Dictionary<string, string>? Variables = null)
{
    public bool Succeeded => StorageState is not null;
}

/// <summary>Performs a scripted UI login once and captures the resulting storage state (and optionally sessionStorage).</summary>
internal static class LoginAuthenticator
{
    private const string ReadSessionStorage =
        "() => { try { return JSON.stringify({ origin: location.origin, items: Object.fromEntries(Object.entries(sessionStorage)) }); } catch (e) { return null; } }";

    public static async Task<LoginOutcome> LoginAsync(
        BrowserSession session, PerfLensConfig config, string outputDirectory, IProgressReporter progress, ICollection<string> warnings, CancellationToken ct)
    {
        var login = config.Auth.Login;
        var sessionStorage = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (login is null || login.Steps.Count == 0)
            return Fail("Login auth configured without steps.", null, progress, warnings, sessionStorage);

        var secrets = login.Steps
            .Where(s => s.Action is LoginAction.Fill or LoginAction.Press && !string.IsNullOrEmpty(s.Value))
            .Select(s => s.Value!)
            .ToList();
        var timeoutMs = Math.Max(1000, login.TimeoutMs);
        var clock = Stopwatch.StartNew();
        float Remaining() => (float)Math.Max(1, timeoutMs - clock.Elapsed.TotalMilliseconds);
        var signedOut = SignedOutDetector.Compile(config.Auth.SignedOutUrlPatterns, null);

        var url = UrlUtils.Resolve(config.Target.BaseUrl, login.Url);
        progress.Info($"Logging in at {UrlUtils.RedactSecrets(url)}");
        string stage = "open login page";
        IBrowserContext? context = null;
        IPage? page = null;
        try
        {
            context = await session.NewContextAsync(authenticated: false);
            context.SetDefaultTimeout(timeoutMs);
            context.SetDefaultNavigationTimeout(timeoutMs);
            page = await context.NewPageAsync();
            await page.GotoAsync(url, new PageGotoOptions { Timeout = Remaining() });

            for (var i = 0; i < login.Steps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var step = login.Steps[i];
                stage = "step " + StepRunner.Describe(step, i);
                progress.Debug($"Login {stage}");
                // sessionStorage is per origin: capture it before a step that may leave the current origin.
                if (config.Auth.CaptureSessionStorage && step.Action == LoginAction.Goto)
                    await CaptureSessionStorageAsync(page, sessionStorage);
                var describedStage = stage;
                await StepRunner.RunAsync(page, step, config.Target.BaseUrl, Remaining,
                    reason => progress.Debug($"Login {describedStage} skipped: {reason}"), ct);
            }

            stage = "verify success";
            if (!string.IsNullOrWhiteSpace(login.SuccessUrlPattern))
            {
                var pattern = new Regex(login.SuccessUrlPattern);
                await page.WaitForURLAsync(pattern, new PageWaitForURLOptions { Timeout = Remaining(), WaitUntil = WaitUntilState.Commit });
            }
            if (!string.IsNullOrWhiteSpace(login.SuccessSelector))
            {
                await page.Locator(login.SuccessSelector).First.WaitForAsync(
                    new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = Remaining() });
            }
            if (string.IsNullOrWhiteSpace(login.SuccessUrlPattern) && string.IsNullOrWhiteSpace(login.SuccessSelector))
            {
                progress.Debug("No login success condition configured; assuming success after steps.");
                await page.WaitForLoadStateAsync(LoadState.Load, new PageWaitForLoadStateOptions { Timeout = Remaining() });
            }
            if (SignedOutDetector.Check(page.Url, signedOut) is { } signedOutError)
                throw new InvalidOperationException(signedOutError);

            if (config.Auth.CaptureSessionStorage)
            {
                await CaptureSessionStorageAsync(page, sessionStorage);
                progress.Debug($"Captured sessionStorage for {string.Join(", ", sessionStorage.Keys)}");
            }

            var variables = CaptureVariables(page.Url, login.CaptureFromUrl);
            var state = await context.StorageStateAsync();
            progress.Info($"Login succeeded ({clock.ElapsedMilliseconds} ms), ended on {UrlUtils.RedactSecrets(page.Url)}.");
            foreach (var (k, v) in variables.Where(kv => kv.Key != UrlVariables.FinalUrl))
                progress.Info($"Captured {{{{{k}}}}} = {v}");
            return new LoginOutcome(state, sessionStorage, null, variables);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            var screenshot = await SaveFailureScreenshotAsync(page, config, outputDirectory);
            var where = page is null ? "" : $" (page: {SafeUrl(page)})";
            var shot = screenshot is null ? "" : $" Screenshot: {screenshot}.";
            return Fail($"Login failed at {stage}: {ErrorText.Short(ex, secrets)}{where}.{shot}", null, progress, warnings, sessionStorage);
        }
        finally
        {
            await BrowserSession.CloseQuietlyAsync(context);
        }
    }

    internal static Dictionary<string, string> CaptureVariables(string finalUrl, string? pattern)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [UrlVariables.FinalUrl] = finalUrl };
        if (string.IsNullOrWhiteSpace(pattern)) return vars;
        var rx = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        var m = rx.Match(finalUrl);
        if (!m.Success)
            throw new InvalidOperationException($"auth.login.captureFromUrl '{pattern}' did not match the URL login ended on ({UrlUtils.RedactSecrets(finalUrl)}).");
        foreach (var name in rx.GetGroupNames().Where(n => !int.TryParse(n, out _)))
            if (m.Groups[name].Success) vars[name] = m.Groups[name].Value;
        return vars;
    }

    private static async Task CaptureSessionStorageAsync(IPage page, Dictionary<string, Dictionary<string, string>> into)
    {
        try
        {
            var json = await page.EvaluateAsync<string?>(ReadSessionStorage);
            if (string.IsNullOrEmpty(json)) return;
            using var doc = JsonDocument.Parse(json);
            var origin = doc.RootElement.GetProperty("origin").GetString();
            if (string.IsNullOrEmpty(origin) || origin == "null") return;
            var items = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.GetProperty("items").EnumerateObject())
                items[p.Name] = p.Value.GetString() ?? "";
            if (items.Count > 0) into[origin] = items;
        }
        catch (Exception ex) when (ex is PlaywrightException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
        }
    }

    /// <summary>A screenshot of where login stopped (password fields render masked) - the quickest way to see why.</summary>
    private static async Task<string?> SaveFailureScreenshotAsync(IPage? page, PerfLensConfig config, string outputDirectory)
    {
        if (page is null || string.IsNullOrEmpty(outputDirectory) || !(config.Browser.CaptureScreenshots || config.Browser.TraceOnFailure)) return null;
        try
        {
            var directory = Path.Combine(outputDirectory, "screenshots");
            Directory.CreateDirectory(directory);
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(directory, "login-failed.png"), Type = ScreenshotType.Png });
            return "screenshots/login-failed.png";
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string SafeUrl(IPage page)
    {
        try { return UrlUtils.RedactSecrets(page.Url); }
        catch (PlaywrightException) { return "?"; }
    }

    private static LoginOutcome Fail(string message, string? state, IProgressReporter progress, ICollection<string> warnings,
        Dictionary<string, Dictionary<string, string>> sessionStorage)
    {
        warnings.Add(message);
        progress.Warn(message);
        return new LoginOutcome(state, sessionStorage, message);
    }
}
