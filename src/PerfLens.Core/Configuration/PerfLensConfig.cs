using System.Text.Json.Serialization;

namespace PerfLens.Core.Configuration;

/// <summary>Root configuration for a PerfLens benchmark run. Loaded from YAML or JSON.</summary>
public sealed class PerfLensConfig
{
    public string Name { get; set; } = "PerfLens run";
    public string? Description { get; set; }
    public TargetConfig Target { get; set; } = new();
    public AuthConfig Auth { get; set; } = new();
    public List<PageConfig> Pages { get; set; } = new();
    /// <summary>Scripted multi-step user flows; each measured step is timed separately.</summary>
    public List<JourneyConfig> Journeys { get; set; } = new();
    public CrawlConfig Crawl { get; set; } = new();
    public BrowserConfig Browser { get; set; } = new();
    public ApiLoadConfig Api { get; set; } = new();
    public ThresholdsConfig Thresholds { get; set; } = new();
    public OutputConfig Output { get; set; } = new();
    public NotifyConfig Notify { get; set; } = new();
}

public sealed class NotifyConfig
{
    public EmailConfig Email { get; set; } = new();
}

public enum EmailTransport
{
    /// <summary>Outlook desktop when available (Windows or WSL), otherwise SMTP when smtp.host is set.</summary>
    Auto,
    /// <summary>The signed-in Outlook desktop app via COM; no password needed. Works from Windows and WSL.</summary>
    Outlook,
    Smtp,
}

public enum NotifyWhen { Always, OnFailure, OnSuccess }

/// <summary>Emails a run summary with the reports attached once the run finished.</summary>
public sealed class EmailConfig
{
    public bool Enabled { get; set; }
    /// <summary>Recipients; entries may hold several addresses separated by ';' or ','. Use ${ENV:NAME} to keep addresses out of the config.</summary>
    public List<string> To { get; set; } = new();
    public List<string> Cc { get; set; } = new();
    /// <summary>Sender address; required for SMTP, ignored by Outlook (sends as the signed-in account).</summary>
    public string? From { get; set; }
    public EmailTransport Transport { get; set; } = EmailTransport.Auto;
    public NotifyWhen When { get; set; } = NotifyWhen.Always;
    /// <summary>Outlook only: open the message for review instead of sending it.</summary>
    public bool Draft { get; set; }
    public string SubjectPrefix { get; set; } = "PerfLens";
    /// <summary>Report files to attach: html, md, json, csv (each written format can be attached).</summary>
    public List<string> Attach { get; set; } = new() { "html", "md" };
    /// <summary>Also attach a zip of the output folder (screenshots included, traces excluded).</summary>
    public bool AttachZip { get; set; }
    /// <summary>Attachments that would push the message above this size are left out (and listed in the body).</summary>
    public double MaxAttachmentMb { get; set; } = 15;
    public SmtpConfig Smtp { get; set; } = new();
}

public sealed class SmtpConfig
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? Username { get; set; }
    /// <summary>Use ${ENV:NAME}; never put the password in the file.</summary>
    public string? Password { get; set; }
    public int TimeoutMs { get; set; } = 60000;
}

public sealed class TargetConfig
{
    /// <summary>Base URL of the application under test, e.g. https://staging.example.com.</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Extra HTTP headers sent with every browser and API request.</summary>
    public Dictionary<string, string> Headers { get; set; } = new();
    public List<CookieConfig> Cookies { get; set; } = new();
    public bool IgnoreHttpsErrors { get; set; }
    public string? UserAgent { get; set; }
    /// <summary>
    /// Extra hosts that belong to the application (not third-party): "api.example.com", "*.example.com"
    /// or an origin like "https://login.example.com". Used for third-party tagging, endpoint discovery
    /// and sharing session cookies with API load tests.
    /// </summary>
    public List<string> FirstPartyHosts { get; set; } = new();
}

public sealed class CookieConfig
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    /// <summary>Defaults to the host of Target.BaseUrl.</summary>
    public string? Domain { get; set; }
    public string Path { get; set; } = "/";
}

public enum AuthType { None, Headers, Login, StorageState }

public sealed class AuthConfig
{
    public AuthType Type { get; set; } = AuthType.None;
    /// <summary>For Type=Headers, e.g. Authorization: Bearer ${ENV:TOKEN}.</summary>
    public Dictionary<string, string> Headers { get; set; } = new();
    /// <summary>For Type=Login: a scripted UI login performed once before measuring.</summary>
    public LoginConfig? Login { get; set; }
    /// <summary>For Type=StorageState: path to a Playwright storage state JSON file.</summary>
    public string? StorageStatePath { get; set; }
    /// <summary>Reuse the authenticated browser cookies for API load tests.</summary>
    public bool ShareCookiesWithApi { get; set; } = true;
    /// <summary>
    /// Stop the run when authentication fails (every page and journey is reported unavailable) instead of
    /// measuring the application signed out.
    /// </summary>
    public bool FailOnError { get; set; }
    /// <summary>
    /// Regexes for "signed out" URLs (e.g. the login page). A page or journey that ends up on a matching URL
    /// fails instead of being measured as a success; login also fails when it finishes on one.
    /// </summary>
    public List<string> SignedOutUrlPatterns { get; set; } = new();
    /// <summary>
    /// Capture sessionStorage at the end of a scripted login and restore it in every measured context
    /// (Playwright storage state only carries cookies and localStorage).
    /// </summary>
    public bool CaptureSessionStorage { get; set; }
}

public sealed class LoginConfig
{
    /// <summary>Login page URL, relative to BaseUrl or absolute.</summary>
    public string Url { get; set; } = "/login";
    public List<LoginStep> Steps { get; set; } = new();
    /// <summary>Regex the URL must match after login for it to count as successful.</summary>
    public string? SuccessUrlPattern { get; set; }
    /// <summary>CSS selector that must be visible after login.</summary>
    public string? SuccessSelector { get; set; }
    /// <summary>
    /// Regex with named groups applied to the URL where login ended, e.g. <c>/ui/(?&lt;binding&gt;[a-z0-9]+)/</c>.
    /// Each group becomes a <c>{{name}}</c> variable usable in page paths, journey start paths and Goto steps;
    /// <c>{{login.finalUrl}}</c> is always available. For apps whose URL depends on how the session was opened.
    /// </summary>
    public string? CaptureFromUrl { get; set; }
    public int TimeoutMs { get; set; } = 30000;
}

public enum LoginAction
{
    Fill, Click, Press, WaitForSelector, WaitForUrl, Wait,
    /// <summary>Navigate to <c>value</c> (relative to BaseUrl or absolute).</summary>
    Goto,
    Hover,
    /// <summary>Select an option of a &lt;select&gt; by label, falling back to value.</summary>
    SelectOption,
    /// <summary>Wait until <c>selector</c> is hidden or detached (e.g. a "Loading" indicator).</summary>
    WaitForHidden,
    /// <summary>Wait for the page's network to be idle.</summary>
    WaitForNetworkIdle,
    /// <summary>Type <c>value</c> key by key (<see cref="LoginStep.DelayMs"/> apart) for search-as-you-type inputs.</summary>
    Type,
}

public enum WhenState { Visible, Attached }

/// <summary>One scripted browser action, used by login steps and journey steps.</summary>
public class LoginStep
{
    public LoginAction Action { get; set; }
    public string? Selector { get; set; }
    /// <summary>
    /// Value for Fill/Press/SelectOption, URL for Goto, URL regex for WaitForUrl, milliseconds for Wait.
    /// Supports ${ENV:NAME}.
    /// </summary>
    public string? Value { get; set; }
    /// <summary>Run the step only if this selector becomes visible within <see cref="WhenTimeoutMs"/>; otherwise skip it.</summary>
    public string? When { get; set; }
    public int WhenTimeoutMs { get; set; } = 5000;
    /// <summary>What "present" means for <see cref="When"/>: Visible (default) or Attached (in the DOM, e.g. a hidden hover-menu entry).</summary>
    public WhenState WhenState { get; set; } = WhenState.Visible;
    /// <summary>A failing optional step is logged and skipped instead of failing the sequence.</summary>
    public bool Optional { get; set; }
    /// <summary>Click/Hover without actionability checks (for hover-only menus and overlays).</summary>
    public bool Force { get; set; }
    /// <summary>Click: dispatch the click event on the element directly, which also works on hidden elements (like element.click()).</summary>
    public bool Dispatch { get; set; }
    /// <summary>Per-step timeout; defaults to the sequence's remaining time.</summary>
    public int? TimeoutMs { get; set; }
    /// <summary>Delay between key presses for Type.</summary>
    public int DelayMs { get; set; } = 50;
}

public enum WaitUntil { Load, DomContentLoaded, NetworkIdle, Commit }

public sealed class PageConfig
{
    public string Name { get; set; } = "";
    /// <summary>Path relative to BaseUrl (e.g. /products) or an absolute URL.</summary>
    public string Path { get; set; } = "/";
    /// <summary>Optional selector that must appear before the page counts as ready.</summary>
    public string? WaitForSelector { get; set; }
    public WaitUntil? WaitUntil { get; set; }
    /// <summary>Overrides Browser.Iterations for this page.</summary>
    public int? Iterations { get; set; }
    /// <summary>Optional selector that must be hidden/detached before the page counts as ready (e.g. "text=Loading").</summary>
    public string? WaitForHiddenSelector { get; set; }
    /// <summary>URL regexes that make an iteration fail (added to auth.signedOutUrlPatterns).</summary>
    public List<string> FailIfUrlMatches { get; set; } = new();
    /// <summary>Per-page thresholds; override the global page thresholds.</summary>
    public PageThresholds? Thresholds { get; set; }
}

/// <summary>
/// A scripted user flow, e.g. open dashboard, create a quote, save it. Each iteration runs in a fresh
/// authenticated context: it opens <see cref="StartPath"/>, waits for <see cref="WaitForSelector"/>, then
/// runs the steps. Steps with <see cref="JourneyStep.Measure"/> are timed from the action until their
/// ready condition. Journeys can change data in the application: they are never derived automatically.
/// </summary>
public sealed class JourneyConfig
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string StartPath { get; set; } = "/";
    public string? WaitForSelector { get; set; }
    public string? WaitForHiddenSelector { get; set; }
    public List<JourneyStep> Steps { get; set; } = new();
    /// <summary>Measured iterations. Defaults to 1 because journeys may create records.</summary>
    public int Iterations { get; set; } = 1;
    public int WarmupIterations { get; set; }
    public List<string> FailIfUrlMatches { get; set; } = new();
}

public sealed class JourneyStep : LoginStep
{
    /// <summary>Name shown in the report; required for measured steps.</summary>
    public string? Name { get; set; }
    /// <summary>Time this step: from the action until the ready condition below holds.</summary>
    public bool Measure { get; set; }
    /// <summary>Ready condition: selector that must be visible after the action.</summary>
    public string? WaitForSelector { get; set; }
    /// <summary>Ready condition: selector that must be hidden after the action (e.g. a spinner).</summary>
    public string? WaitForHiddenSelector { get; set; }
    /// <summary>Ready condition: URL regex the page must reach after the action.</summary>
    public string? WaitForUrl { get; set; }
    /// <summary>Ready condition: wait for network idle after the action.</summary>
    public bool WaitForNetworkIdle { get; set; }
    /// <summary>
    /// Ready condition: JavaScript expression that must become truthy, e.g.
    /// <c>document.querySelector('#item-name-0')?.value</c> (for inputs filled asynchronously).
    /// </summary>
    public string? WaitForFunction { get; set; }
    /// <summary>Threshold for the step's duration (thresholds.pageStatistic over iterations); a breach fails the run like other thresholds.</summary>
    public double? MaxMs { get; set; }
}

public sealed class CrawlConfig
{
    public bool Enabled { get; set; }
    /// <summary>Crawl seeds relative to BaseUrl. Defaults to "/".</summary>
    public List<string> StartPaths { get; set; } = new() { "/" };
    public int MaxDepth { get; set; } = 2;
    public int MaxPages { get; set; } = 20;
    /// <summary>Only URLs matching at least one regex are kept (empty = all).</summary>
    public List<string> Include { get; set; } = new();
    /// <summary>URLs matching any regex are skipped (e.g. logout links).</summary>
    public List<string> Exclude { get; set; } = new() { "(?i)logout", "(?i)signout", "(?i)delete" };
    public bool SameOriginOnly { get; set; } = true;
    public bool IgnoreQueryString { get; set; } = true;
    public bool IgnoreFragments { get; set; } = true;
}

public enum BrowserEngine { Chromium, Firefox, Webkit }
public enum CacheMode { Cold, Warm }
public enum NetworkProfile { None, Fast3G, Slow4G, Regular4G, Custom }

public sealed class BrowserConfig
{
    public BrowserEngine Engine { get; set; } = BrowserEngine.Chromium;
    public bool Headless { get; set; } = true;
    /// <summary>Measured iterations per page.</summary>
    public int Iterations { get; set; } = 5;
    /// <summary>Unmeasured warm-up loads per page (recorded with IsWarmup=true, excluded from stats).</summary>
    public int WarmupIterations { get; set; } = 1;
    /// <summary>Cold = fresh browser context per iteration (empty cache). Warm = one context per page.</summary>
    public CacheMode CacheMode { get; set; } = CacheMode.Cold;
    public int ViewportWidth { get; set; } = 1366;
    public int ViewportHeight { get; set; } = 768;
    /// <summary>Optional Playwright device name, e.g. "iPhone 13" or "Pixel 7". Overrides viewport.</summary>
    public string? Device { get; set; }
    public NetworkProfile NetworkProfile { get; set; } = NetworkProfile.None;
    public CustomNetwork? CustomNetwork { get; set; }
    /// <summary>CPU slowdown factor (1 = none, 4 = mid-tier mobile). Chromium only.</summary>
    public double CpuThrottlingRate { get; set; } = 1;
    public int NavigationTimeoutMs { get; set; } = 30000;
    /// <summary>Time to wait after the ready condition so LCP/CLS/long tasks settle.</summary>
    public int SettleMs { get; set; } = 1500;
    public WaitUntil WaitUntil { get; set; } = WaitUntil.Load;
    public bool CaptureScreenshots { get; set; } = true;
    public bool CaptureApiCalls { get; set; } = true;
    /// <summary>
    /// Save a Playwright trace (traces/*.zip: DOM snapshots, screenshots, network) for failed iterations and
    /// failed logins. Open with "npx playwright show-trace". Traces can contain session data; keep them private.
    /// </summary>
    public bool TraceOnFailure { get; set; }
    /// <summary>Re-run a failed measured iteration up to this many times before recording the failure.</summary>
    public int RetryFailedIterations { get; set; }
    /// <summary>Number of largest/slowest resources kept per iteration.</summary>
    public int TopResources { get; set; } = 15;
}

public sealed class CustomNetwork
{
    public double LatencyMs { get; set; } = 150;
    public double DownloadKbps { get; set; } = 1600;
    public double UploadKbps { get; set; } = 750;
}

public enum LoadMode
{
    /// <summary>Fixed number of concurrent virtual users, each sending back-to-back requests.</summary>
    Closed,
    /// <summary>Fixed arrival rate (requests/second) regardless of response time. Avoids coordinated omission.</summary>
    Open
}

public sealed class ApiLoadConfig
{
    public bool Enabled { get; set; }
    public List<ApiEndpointConfig> Endpoints { get; set; } = new();
    /// <summary>Also load-test GET API calls discovered while benchmarking pages.</summary>
    public bool UseDiscoveredEndpoints { get; set; }
    public int MaxDiscoveredEndpoints { get; set; } = 10;
    public LoadProfile Profile { get; set; } = new();
}

public sealed class ApiEndpointConfig
{
    public string Name { get; set; } = "";
    /// <summary>Relative to BaseUrl or absolute.</summary>
    public string Url { get; set; } = "";
    public string Method { get; set; } = "GET";
    public Dictionary<string, string> Headers { get; set; } = new();
    public string? Body { get; set; }
    public string ContentType { get; set; } = "application/json";
    /// <summary>Status codes counted as success. Empty = any 2xx/3xx.</summary>
    public List<int> ExpectedStatus { get; set; } = new();
    /// <summary>Per-endpoint load profile override.</summary>
    public LoadProfile? Profile { get; set; }
    public ApiThresholds? Thresholds { get; set; }
}

public sealed class LoadProfile
{
    public LoadMode Mode { get; set; } = LoadMode.Closed;
    public int Concurrency { get; set; } = 10;
    public double RatePerSecond { get; set; } = 20;
    public int DurationSeconds { get; set; } = 20;
    public int WarmupSeconds { get; set; } = 3;
    public int TimeoutMs { get; set; } = 10000;
    /// <summary>Optional hard cap on measured requests.</summary>
    public int? MaxRequests { get; set; }
}

public sealed class ThresholdsConfig
{
    /// <summary>Statistic used for page thresholds: p50, p75, p90, p95, mean, max.</summary>
    public string PageStatistic { get; set; } = "p75";
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public PageThresholds Page { get; set; } = PageThresholds.Defaults();
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public ApiThresholds Api { get; set; } = ApiThresholds.Defaults();
    /// <summary>Fail the run (non-zero exit code) when any threshold fails.</summary>
    public bool FailOnThresholdBreach { get; set; } = true;
    /// <summary>Minimum overall score (0-100). Null = not enforced.</summary>
    public double? MinScore { get; set; }
}

/// <summary>
/// Page limits. Unset (null) fields inherit from the global thresholds.page block, whose defaults
/// come from <see cref="Defaults"/>. Set a field to null in the global block to disable it.
/// </summary>
public sealed class PageThresholds
{
    public double? TtfbMs { get; set; }
    public double? FcpMs { get; set; }
    public double? LcpMs { get; set; }
    public double? Cls { get; set; }
    public double? TbtMs { get; set; }
    public double? LoadMs { get; set; }
    /// <summary>Navigation start until the page's ready condition (waitForSelector / waitForHiddenSelector) held.</summary>
    public double? ReadyMs { get; set; }
    public double? PageWeightKb { get; set; }
    public double? RequestCount { get; set; }
    public int? MaxConsoleErrors { get; set; }

    public static PageThresholds Defaults() => new()
    {
        TtfbMs = 800, FcpMs = 1800, LcpMs = 2500, Cls = 0.1, TbtMs = 200,
        LoadMs = 4000, PageWeightKb = 3000, RequestCount = 120, MaxConsoleErrors = 0,
    };
}

/// <summary>API limits. Unset fields inherit from thresholds.api, whose defaults come from <see cref="Defaults"/>.</summary>
public sealed class ApiThresholds
{
    public double? P50Ms { get; set; }
    public double? P95Ms { get; set; }
    public double? P99Ms { get; set; }
    public double? ErrorRatePct { get; set; }
    public double? MinRps { get; set; }

    public static ApiThresholds Defaults() => new() { P95Ms = 800, P99Ms = 1500, ErrorRatePct = 1 };
}

public sealed class OutputConfig
{
    public string Directory { get; set; } = "perflens-results";
    /// <summary>html, json, md, csv.</summary>
    public List<string> Formats { get; set; } = new() { "html", "json", "md", "csv" };
    /// <summary>Each run writes to Directory/&lt;timestamp&gt; when true.</summary>
    public bool TimestampedSubfolder { get; set; } = true;
    /// <summary>Previous results.json to compare against for regressions.</summary>
    public string? BaselinePath { get; set; }
    public double RegressionTolerancePct { get; set; } = 10;
    public string? RunLabel { get; set; }
}
