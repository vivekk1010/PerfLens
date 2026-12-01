using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PerfLens.Core.Configuration;
using PerfLens.Core.Utilities;

namespace PerfLens.Browser.Internal;

internal enum StepOutcome { Ran, Skipped }

/// <summary>Executes one scripted browser action (login or journey step), honouring when/optional/force/timeout.</summary>
internal static class StepRunner
{
    /// <summary>Picks the option to select: exact label/text, then exact value, then case-insensitive "contains" on the text.</summary>
    internal const string FindOptionScript = """
        (e, v) => {
          if (!e || !e.options) return null;
          const o = Array.from(e.options), lc = String(v).toLowerCase();
          const m = o.find(x => x.label === v || x.text.trim() === v)
                 || o.find(x => x.value === v)
                 || o.find(x => x.text.toLowerCase().includes(lc));
          return m ? m.value : null;
        }
        """;

    /// <param name="remaining">Time left for the whole sequence (ms); a step's own timeoutMs wins when set.</param>
    /// <param name="onSkipped">Called with a reason when the step was skipped (when-selector absent or optional step failed).</param>
    public static async Task<StepOutcome> RunAsync(
        IPage page, LoginStep step, string baseUrl, Func<float> remaining, Action<string> onSkipped, CancellationToken ct,
        Func<string, string>? expand = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(step.When))
        {
            var waitMs = (float)Math.Min(Math.Max(0, step.WhenTimeoutMs), remaining());
            var state = step.WhenState == WhenState.Attached ? WaitForSelectorState.Attached : WaitForSelectorState.Visible;
            if (!await IsPresentWithinAsync(page, step.When, waitMs, state))
            {
                onSkipped($"'{step.When}' not {(state == WaitForSelectorState.Attached ? "present" : "visible")} within {waitMs:F0} ms");
                return StepOutcome.Skipped;
            }
        }

        float timeout = step.TimeoutMs is { } t ? Math.Min(t, Math.Max(1, remaining())) : remaining();
        try
        {
            await ExecuteAsync(page, step, baseUrl, timeout, ct, expand);
            return StepOutcome.Ran;
        }
        catch (Exception ex) when (step.Optional && ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            onSkipped($"optional step failed: {ErrorText.Short(ex)}");
            return StepOutcome.Skipped;
        }
    }

    private static async Task ExecuteAsync(IPage page, LoginStep step, string baseUrl, float timeout, CancellationToken ct, Func<string, string>? expand)
    {
        switch (step.Action)
        {
            case LoginAction.Fill:
                await Locate(page, step).FillAsync(step.Value ?? "", new LocatorFillOptions { Timeout = timeout, Force = step.Force });
                break;
            case LoginAction.Type:
                await Locate(page, step).PressSequentiallyAsync(step.Value ?? "", new LocatorPressSequentiallyOptions { Delay = Math.Max(0, step.DelayMs), Timeout = timeout });
                break;
            case LoginAction.Click when step.Dispatch:
                await Locate(page, step).DispatchEventAsync("click", null, new LocatorDispatchEventOptions { Timeout = timeout });
                break;
            case LoginAction.Click:
                await Locate(page, step).ClickAsync(new LocatorClickOptions { Timeout = timeout, Force = step.Force });
                break;
            case LoginAction.Hover:
                await Locate(page, step).HoverAsync(new LocatorHoverOptions { Timeout = timeout, Force = step.Force });
                break;
            case LoginAction.Press:
                if (string.IsNullOrWhiteSpace(step.Value)) throw new ArgumentException("Press step requires a key in 'value'.");
                if (string.IsNullOrWhiteSpace(step.Selector)) await page.Keyboard.PressAsync(step.Value);
                else await Locate(page, step).PressAsync(step.Value, new LocatorPressOptions { Timeout = timeout });
                break;
            case LoginAction.SelectOption:
                await SelectOptionAsync(page, step, timeout);
                break;
            case LoginAction.WaitForSelector:
                await Locate(page, step).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = timeout });
                break;
            case LoginAction.WaitForHidden:
                await Locate(page, step).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = timeout });
                break;
            case LoginAction.WaitForUrl:
                if (string.IsNullOrWhiteSpace(step.Value)) throw new ArgumentException("WaitForUrl step requires a URL regex in 'value'.");
                await page.WaitForURLAsync(new Regex(step.Value), new PageWaitForURLOptions { Timeout = timeout, WaitUntil = WaitUntilState.Commit });
                break;
            case LoginAction.WaitForNetworkIdle:
                await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = timeout });
                break;
            case LoginAction.Goto:
                if (string.IsNullOrWhiteSpace(step.Value)) throw new ArgumentException("Goto step requires a URL in 'value'.");
                await page.GotoAsync(UrlUtils.Resolve(baseUrl, expand is null ? step.Value : expand(step.Value)), new PageGotoOptions { Timeout = timeout, WaitUntil = WaitUntilState.Load });
                break;
            case LoginAction.Wait:
                var ms = int.TryParse(step.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 1000;
                await Task.Delay(Math.Clamp(ms, 0, (int)timeout), ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step), step.Action, "Unknown action.");
        }
    }

    private static async Task SelectOptionAsync(IPage page, LoginStep step, float timeout)
    {
        var wanted = step.Value ?? "";
        var select = Locate(page, step);
        await select.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = timeout });
        var value = await select.EvaluateAsync<string?>(FindOptionScript, wanted);
        if (value is null) throw new InvalidOperationException($"No option matching '{wanted}' in {step.Selector}.");
        await select.SelectOptionAsync(new[] { new SelectOptionValue { Value = value } }, new LocatorSelectOptionOptions { Timeout = timeout });
    }

    /// <summary>Waits for a visible match without throwing; false on timeout.</summary>
    public static Task<bool> IsVisibleWithinAsync(IPage page, string selector, float timeoutMs) =>
        IsPresentWithinAsync(page, selector, timeoutMs, WaitForSelectorState.Visible);

    /// <summary>Waits for a match in the given state without throwing; false on timeout.</summary>
    public static async Task<bool> IsPresentWithinAsync(IPage page, string selector, float timeoutMs, WaitForSelectorState state)
    {
        try
        {
            await page.Locator(selector).First.WaitForAsync(new LocatorWaitForOptions { State = state, Timeout = Math.Max(1, timeoutMs) });
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (PlaywrightException ex) when (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase)) { return false; }
    }

    private static ILocator Locate(IPage page, LoginStep step)
    {
        if (string.IsNullOrWhiteSpace(step.Selector))
            throw new ArgumentException($"{step.Action} step requires a selector.");
        return page.Locator(step.Selector).First;
    }

    /// <summary>"Name" for named journey steps, else "#3 Click #submit".</summary>
    public static string Describe(LoginStep step, int index) =>
        step is JourneyStep { Name: { Length: > 0 } name } ? name
            : $"#{index + 1} {step.Action}{(string.IsNullOrWhiteSpace(step.Selector) ? "" : " " + step.Selector)}";
}

/// <summary>Detects iterations that ended on a "signed out" URL (login page), which otherwise look like HTTP 200 successes.</summary>
internal static class SignedOutDetector
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static List<Regex> Compile(IEnumerable<string>? global, IEnumerable<string>? local) =>
        (global ?? []).Concat(local ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .Select(p => new Regex(p, RegexOptions.CultureInvariant, RegexTimeout))
            .ToList();

    /// <returns>Error text when <paramref name="url"/> matches a pattern; otherwise null.</returns>
    public static string? Check(string? url, IReadOnlyList<Regex> patterns)
    {
        if (string.IsNullOrEmpty(url) || patterns.Count == 0) return null;
        foreach (var rx in patterns)
        {
            try
            {
                if (rx.IsMatch(url)) return $"Ended on a signed-out URL ({UrlUtils.RedactSecrets(url)} matches '{rx}'); the session was not accepted.";
            }
            catch (RegexMatchTimeoutException) { }
        }
        return null;
    }
}
