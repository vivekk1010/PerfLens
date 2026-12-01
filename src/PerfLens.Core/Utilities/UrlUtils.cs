using System.Text.RegularExpressions;

namespace PerfLens.Core.Utilities;

public static partial class UrlUtils
{
    /// <summary>Resolves a path or absolute URL against the base URL.</summary>
    public static string Resolve(string baseUrl, string pathOrUrl)
    {
        if (TryHttpUri(pathOrUrl, out var abs))
            return abs.ToString();
        var b = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
        return new Uri(b, pathOrUrl.TrimStart('/')).ToString();
    }

    /// <summary>
    /// Absolute http(s) URL only. On Unix, Uri.TryCreate treats "/path" as an absolute file:// URI,
    /// so the scheme must be checked explicitly.
    /// </summary>
    public static bool TryHttpUri(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
        {
            uri = u;
            return true;
        }
        uri = null!;
        return false;
    }

    public static bool SameOrigin(string a, string b) =>
        TryHttpUri(a, out var ua) && TryHttpUri(b, out var ub) &&
        string.Equals(ua.Scheme, ub.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ua.Host, ub.Host, StringComparison.OrdinalIgnoreCase) && ua.Port == ub.Port;

    /// <summary>
    /// True when <paramref name="url"/> is same-origin with <paramref name="baseUrl"/> or its host matches one of
    /// <paramref name="firstPartyHosts"/>: an exact host ("api.example.com"), a wildcard ("*.example.com", which also
    /// matches "example.com") or an origin ("https://api.example.com:8443", which must match scheme and port too).
    /// </summary>
    public static bool IsFirstParty(string url, string baseUrl, IEnumerable<string>? firstPartyHosts)
    {
        if (SameOrigin(url, baseUrl)) return true;
        if (firstPartyHosts is null || !TryHttpUri(url, out var u)) return false;
        foreach (var raw in firstPartyHosts)
        {
            var entry = raw?.Trim();
            if (string.IsNullOrEmpty(entry)) continue;
            if (entry.Contains("://", StringComparison.Ordinal))
            {
                if (SameOrigin(url, entry)) return true;
                continue;
            }
            if (HostMatches(u.Host, entry)) return true;
        }
        return false;
    }

    /// <summary>Exact host or "*.domain" wildcard (the wildcard also matches the bare domain). Case-insensitive.</summary>
    public static bool HostMatches(string host, string pattern)
    {
        if (string.IsNullOrEmpty(host) || string.IsNullOrWhiteSpace(pattern)) return false;
        pattern = pattern.Trim();
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var domain = pattern[2..];
            return host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        }
        return host.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^(\d+|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{24,})$")]
    private static partial Regex IdSegment();

    /// <summary>Replaces numeric, GUID and long hex path segments with {id} and drops the query string.</summary>
    public static string NormalizeApiUrl(string url)
    {
        if (!TryHttpUri(url, out var u)) return url;
        var segments = u.AbsolutePath.Split('/').Select(s => IdSegment().IsMatch(s) ? "{id}" : s);
        return $"{u.Scheme}://{u.Authority}{string.Join('/', segments)}";
    }

    /// <summary>Canonical form for crawl de-duplication.</summary>
    public static string Canonicalize(string url, bool ignoreQuery, bool ignoreFragment)
    {
        if (!TryHttpUri(url, out var u)) return url;
        var builder = new UriBuilder(u) { Host = u.Host.ToLowerInvariant() };
        if (ignoreFragment) builder.Fragment = "";
        if (ignoreQuery) builder.Query = "";
        var s = builder.Uri.ToString();
        if (s.EndsWith('/') && builder.Path.Length > 1) s = s.TrimEnd('/');
        return s;
    }

    /// <summary>Removes query-string values that look like secrets before URLs are written to reports.</summary>
    public static string RedactSecrets(string url) =>
        SecretQuery().Replace(url, m => m.Groups[1].Value + "=***");

    [GeneratedRegex(@"(?i)\b((?:access_)?token|api[_-]?key|key|secret|password|pwd|sig|signature|auth)=[^&#]*")]
    private static partial Regex SecretQuery();
}
