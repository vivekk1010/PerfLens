using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PerfLens.Core.Abstractions;
using PerfLens.Core.Configuration;
using PerfLens.Core.Results;
using PerfLens.Core.Utilities;

namespace PerfLens.Browser.Internal;

/// <summary>
/// Runs a scripted user flow. Each iteration gets a fresh authenticated context, opens the start page, then executes
/// the steps in order; measured steps are timed from the action until their ready condition, and the network
/// requests they caused are attributed to them.
/// </summary>
internal sealed class JourneyRunner(BrowserSession session, PerfLensConfig config, IProgressReporter progress, string outputDirectory)
{
    private static readonly TimeSpan MaxInFlightWait = TimeSpan.FromSeconds(2);

    private BrowserConfig Browser => config.Browser;

    public async Task<JourneyResult> RunAsync(JourneyConfig journey, int position, int total, string slug, CancellationToken ct)
    {
        var startUrl = UrlUtils.Resolve(config.Target.BaseUrl, session.Expand(journey.StartPath));
        if (UrlVariables.HasPlaceholders(startUrl))
            progress.Warn($"Journey {journey.Name}: unresolved {{{{...}}}} placeholder in startPath (set auth.login.captureFromUrl).");
        var result = new JourneyResult { Name = journey.Name, Description = journey.Description, StartUrl = UrlUtils.RedactSecrets(startUrl) };
        var signedOut = SignedOutDetector.Compile(config.Auth.SignedOutUrlPatterns, journey.FailIfUrlMatches);
        var secrets = journey.Steps.Where(s => s.Action == LoginAction.Fill && !string.IsNullOrEmpty(s.Value)).Select(s => s.Value!).ToList();
        var warmups = Math.Max(0, journey.WarmupIterations);
        var measured = Math.Max(1, journey.Iterations);
        var prefix = $"[journey {position}/{total}] {journey.Name}";
        byte[]? screenshot = null;

        for (var i = 0; i < warmups + measured; i++)
        {
            ct.ThrowIfCancellationRequested();
            var isWarmup = i < warmups;
            var label = isWarmup ? $"warmup {i + 1}/{warmups}" : $"iteration {i - warmups + 1}/{measured}";
            var iteration = new JourneyIteration { Index = i + 1, IsWarmup = isWarmup };
            IBrowserContext? context = null;
            bool tracing = false;
            try
            {
                context = await session.NewContextAsync();
                tracing = await session.StartTracingAsync(context);
                if (tracing) await BrowserSession.StartChunkQuietlyAsync(context);
                var shot = await RunIterationAsync(context, journey, startUrl, iteration, signedOut, secrets, !isWarmup && Browser.CaptureScreenshots, ct);
                if (shot is not null) screenshot = shot;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                iteration.Success = false;
                iteration.Error ??= ErrorText.Short(ex, secrets);
            }
            finally
            {
                if (tracing && context is not null)
                    iteration.TracePath = await BrowserSession.StopChunkAsync(context, keep: !iteration.Success, outputDirectory, $"journey-{slug}-{i + 1}");
                await BrowserSession.CloseQuietlyAsync(context);
            }

            result.Iterations.Add(iteration);
            Report(prefix, label, iteration);
        }

        if (!result.Iterations.Any(i => !i.IsWarmup && i.Success))
        {
            var first = result.Iterations.FirstOrDefault(i => !i.IsWarmup);
            var step = first?.FailedStep is null ? "" : $" at step '{first.FailedStep}'";
            result.Error = $"All {measured} measured iteration(s) failed{step}: {first?.Error ?? "unknown error"}";
        }

        if (screenshot is not null)
            result.ScreenshotPath = await SaveScreenshotAsync(screenshot, "journey-" + slug, ct);
        return result;
    }

    private async Task<byte[]?> RunIterationAsync(IBrowserContext context, JourneyConfig journey, string startUrl, JourneyIteration iteration,
        IReadOnlyList<Regex> signedOut, List<string> secrets, bool captureScreenshot, CancellationToken ct)
    {
        IPage? page = null;
        ICDPSession? cdp = null;
        PageEventCollector? collector = null;
        var total = Stopwatch.StartNew();
        string current = "open start page";
        try
        {
            page = await context.NewPageAsync();
            collector = new PageEventCollector(page);
            cdp = await Throttling.ApplyAsync(context, page, Browser);

            var start = Stopwatch.StartNew();
            await page.GotoAsync(startUrl, new PageGotoOptions { WaitUntil = PageMeasurer.MapWaitUntil(Browser.WaitUntil), Timeout = Browser.NavigationTimeoutMs });
            await WaitReadyAsync(page, journey.WaitForSelector, journey.WaitForHiddenSelector, null, false, null, Browser.NavigationTimeoutMs);
            iteration.StartMs = start.Elapsed.TotalMilliseconds;
            ThrowIfSignedOut(page, signedOut);

            for (var s = 0; s < journey.Steps.Count; s++)
            {
                ct.ThrowIfCancellationRequested();
                var step = journey.Steps[s];
                current = StepRunner.Describe(step, s);
                var timeout = (float)(step.TimeoutMs ?? Browser.NavigationTimeoutMs);
                var mark = collector.CurrentSequence;
                var clock = Stopwatch.StartNew();
                var stepName = current;
                var outcome = await StepRunner.RunAsync(page, step, config.Target.BaseUrl, () => timeout,
                    reason => progress.Debug($"Journey {journey.Name}: step '{stepName}' skipped: {reason}"), ct, session.Expand);
                if (outcome == StepOutcome.Skipped) continue;

                await WaitReadyAsync(page, step.WaitForSelector, step.WaitForHiddenSelector, step.WaitForUrl, step.WaitForNetworkIdle, step.WaitForFunction, timeout);
                var duration = clock.Elapsed.TotalMilliseconds;
                ThrowIfSignedOut(page, signedOut);

                if (step.Measure)
                {
                    await collector.WaitForInFlightAsync(MaxInFlightWait, ct);
                    iteration.Steps.Add(BuildTiming(step.Name!, duration, collector.Snapshot().Where(r => r.Sequence > mark).ToList()));
                }
            }

            iteration.TotalMs = total.Elapsed.TotalMilliseconds;
            iteration.FinalUrl = SafeUrl(page);
            iteration.Success = true;
            CopyMessages(collector, iteration);

            if (captureScreenshot)
            {
                try { return await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png, FullPage = false }); }
                catch (PlaywrightException ex) { progress.Debug($"Screenshot failed for journey {journey.Name}: {ErrorText.Short(ex)}"); }
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            iteration.TotalMs = total.Elapsed.TotalMilliseconds;
            iteration.Success = false;
            iteration.FailedStep = current;
            iteration.FinalUrl = page is null ? null : SafeUrl(page);
            iteration.Error = (page is null ? null : SignedOutDetector.Check(RawUrl(page), signedOut)) ?? ErrorText.Short(ex, secrets);
            if (collector is not null) CopyMessages(collector, iteration);
            return null;
        }
        finally
        {
            collector?.Dispose();
            await Throttling.DetachQuietlyAsync(cdp);
            await BrowserSession.CloseQuietlyAsync(page);
        }
    }

    /// <summary>Ready condition after an action: visible selector, hidden selector, URL, network idle, JS function - in that order.</summary>
    internal static async Task WaitReadyAsync(IPage page, string? visible, string? hidden, string? urlPattern, bool networkIdle, string? function, float timeout)
    {
        if (!string.IsNullOrWhiteSpace(visible))
            await page.Locator(visible).First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = timeout });
        if (!string.IsNullOrWhiteSpace(hidden))
            await page.Locator(hidden).First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = timeout });
        if (!string.IsNullOrWhiteSpace(urlPattern))
            await page.WaitForURLAsync(new Regex(urlPattern), new PageWaitForURLOptions { Timeout = timeout, WaitUntil = WaitUntilState.Commit });
        if (networkIdle)
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = timeout });
        if (!string.IsNullOrWhiteSpace(function))
            await page.WaitForFunctionAsync("() => !!(" + function + ")", null, new PageWaitForFunctionOptions { Timeout = timeout, PollingInterval = 50 });
    }

    private JourneyStepTiming BuildTiming(string name, double durationMs, List<ObservedRequest> requests)
    {
        var counted = requests.Where(r => !r.IsRedirectHop && (r.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || r.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))).ToList();
        return new JourneyStepTiming
        {
            Name = name,
            DurationMs = durationMs,
            Success = true,
            Requests = counted.Count,
            FailedRequests = counted.Count(r => r.Failed || r.Status >= 400),
            // Content-Length based: Resource Timing is not collected per step.
            TransferBytes = counted.Sum(r => r.ContentLength ?? 0),
            ApiCalls = Browser.CaptureApiCalls
                ? counted.Where(r => ResourceClassifier.IsApi(r.ResourceType)).Select(r => ResourceAggregator.ToApiCall(r, null)).ToList()
                : [],
        };
    }

    private static void ThrowIfSignedOut(IPage page, IReadOnlyList<Regex> signedOut)
    {
        if (SignedOutDetector.Check(RawUrl(page), signedOut) is { } error) throw new InvalidOperationException(error);
    }

    private static void CopyMessages(PageEventCollector collector, JourneyIteration iteration)
    {
        iteration.ConsoleErrors = collector.ConsoleErrors.ToList();
        iteration.PageErrors = collector.PageErrors.ToList();
    }

    private async Task<string?> SaveScreenshotAsync(byte[] png, string slug, CancellationToken ct)
    {
        try
        {
            var directory = Path.Combine(outputDirectory, "screenshots");
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, slug + ".png"), png, ct);
            return $"screenshots/{slug}.png";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            progress.Warn($"Could not save screenshot '{slug}.png': {ErrorText.Short(ex)}");
            return null;
        }
    }

    private void Report(string prefix, string label, JourneyIteration iteration)
    {
        if (!iteration.Success)
        {
            var trace = iteration.TracePath is null ? "" : $" (trace: {iteration.TracePath})";
            progress.Warn($"{prefix}  {label}  failed at '{iteration.FailedStep}': {iteration.Error}{trace}");
            return;
        }
        var steps = string.Join(", ", iteration.Steps.Select(s => $"{s.Name} {s.DurationMs.ToString("F0", CultureInfo.InvariantCulture)} ms"));
        progress.Info($"{prefix}  {label}  total {iteration.TotalMs.ToString("F0", CultureInfo.InvariantCulture)} ms{(steps.Length > 0 ? " · " + steps : "")}");
    }

    private static string? RawUrl(IPage page)
    {
        try { return page.Url; }
        catch (PlaywrightException) { return null; }
    }

    private static string? SafeUrl(IPage page)
    {
        try { return UrlUtils.RedactSecrets(page.Url); }
        catch (PlaywrightException) { return null; }
    }
}
