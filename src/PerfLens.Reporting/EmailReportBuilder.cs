using System.Net;
using System.Text;
using PerfLens.Core.Results;
using PerfLens.Core.Statistics;
using PerfLens.Reporting.Internal;

namespace PerfLens.Reporting;

/// <summary>
/// Builds the run-summary email: a subject with the verdict and an HTML body with inline styles only (Outlook and
/// most mail clients ignore &lt;style&gt; blocks and scripts). The full interactive report travels as an attachment.
/// </summary>
public static class EmailReportBuilder
{
    private const int MaxFindings = 8;
    private const string Table = "border-collapse:collapse;font-size:13px;margin:6px 0 14px 0";
    private const string Th = "text-align:left;padding:5px 9px;border-bottom:2px solid #d0d7de;background:#f6f8fa";
    private const string Td = "padding:5px 9px;border-bottom:1px solid #eaeef2";
    private const string TdN = Td + ";text-align:right;white-space:nowrap";

    public static string Subject(RunResult run, string prefix = "PerfLens")
    {
        var a = run.Analysis;
        var verdict = a is null ? "NO ANALYSIS" : a.Passed ? "PASS" : "FAIL";
        var name = string.IsNullOrWhiteSpace(run.Name) ? run.BaseUrl : run.Name;
        var label = string.IsNullOrWhiteSpace(run.Label) ? "" : $" [{run.Label}]";
        var score = a is null ? "" : $" - score {Fmt.Score(a.Score)} ({a.Grade})";
        var p = string.IsNullOrWhiteSpace(prefix) ? "" : prefix.Trim() + " ";
        return $"{p}{verdict}: {name}{label}{score} - {run.StartedAt:yyyy-MM-dd HH:mm}";
    }

    /// <param name="reportLocation">Where the full report lives (path or URL), shown in the body.</param>
    /// <param name="attachments">File names attached to the message.</param>
    /// <param name="omitted">Attachments left out because of the size limit.</param>
    public static string Html(RunResult run, string? reportLocation, IReadOnlyList<string> attachments, IReadOnlyList<string>? omitted = null)
    {
        var a = run.Analysis;
        var stat = ReportFacts.Statistic(run);
        var sb = new StringBuilder(16 * 1024);
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body style=\"font-family:Segoe UI,Arial,sans-serif;color:#1f2328;font-size:14px;line-height:1.45\">");

        var passed = a?.Passed == true;
        var color = a is null ? "#57606a" : passed ? "#1a7f37" : "#cf222e";
        sb.Append("<div style=\"border-left:6px solid ").Append(color).Append(";padding:8px 14px;margin-bottom:14px;background:#f6f8fa\">")
          .Append("<div style=\"font-size:20px;font-weight:600;color:").Append(color).Append("\">")
          .Append(a is null ? "No analysis" : passed ? "PASS" : "FAIL").Append("</div><div style=\"font-size:16px\">")
          .Append(H(string.IsNullOrWhiteSpace(run.Name) ? run.BaseUrl : run.Name)).Append("</div></div>");

        sb.Append("<table style=\"").Append(Table).Append("\">");
        Row(sb, "Base URL", H(run.BaseUrl));
        if (!string.IsNullOrWhiteSpace(run.Label)) Row(sb, "Label", H(run.Label));
        Row(sb, "Started", H(Fmt.Date(run.StartedAt)) + " (" + H(Fmt.Duration(run.FinishedAt - run.StartedAt)) + ")");
        if (a is not null)
        {
            Row(sb, "Score", $"<strong>{Fmt.Score(a.Score)}/100</strong> (grade {H(a.Grade)})");
            Row(sb, "Thresholds", $"{a.Thresholds.Count(t => t.Passed)}/{a.Thresholds.Count} passed");
            Row(sb, "Findings", FindingCounts(a));
        }
        if (run.Environment.BrowserName is not null) Row(sb, "Browser", H($"{run.Environment.BrowserName} {run.Environment.BrowserVersion}"));
        Row(sb, "Machine", H(run.Environment.MachineName));
        sb.Append("</table>");

        if (a?.Highlights.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">Highlights</h3><ul style=\"margin-top:4px\">");
            foreach (var h in a.Highlights) sb.Append("<li>").Append(H(h)).Append("</li>");
            sb.Append("</ul>");
        }

        if (run.Pages.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">Pages (").Append(H(stat)).Append(")</h3><table style=\"").Append(Table).Append("\"><tr>");
            foreach (var h in new[] { "Page", "Status", "Ready", "TTFB", "LCP", "CLS", "TBT", "Weight", "Score" }) sb.Append("<th style=\"").Append(Th).Append("\">").Append(h).Append("</th>");
            sb.Append("</tr>");
            foreach (var p in run.Pages)
            {
                var m = ReportFacts.Metrics(p);
                string V(string metric) => H(Fmt.Metric(metric, ReportFacts.Value(m, metric, stat)));
                bool ok = p.Error is null && ReportFacts.MeasuredCount(p) > 0;
                sb.Append("<tr><td style=\"").Append(Td).Append("\">").Append(H(p.Name)).Append("</td><td style=\"").Append(Td).Append("\">")
                  .Append(Chip(ok ? "ok" : "failed", ok)).Append("</td>");
                foreach (var metric in new[] { MetricNames.WallClock, MetricNames.Ttfb, MetricNames.Lcp, MetricNames.Cls, MetricNames.Tbt, MetricNames.TransferKb })
                    sb.Append("<td style=\"").Append(TdN).Append("\">").Append(V(metric)).Append("</td>");
                sb.Append("<td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Score(ReportFacts.Score(p)))).Append("</td></tr>");
                if (p.Error is not null)
                    sb.Append("<tr><td colspan=\"9\" style=\"").Append(Td).Append(";color:#cf222e;font-size:12px\">").Append(H(Trim(p.Error, 300))).Append("</td></tr>");
            }
            sb.Append("</table>");
        }

        if (run.Journeys?.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">Journeys (").Append(H(stat)).Append(")</h3>");
            foreach (var j in run.Journeys)
            {
                var js = j.Summary;
                bool ok = j.Error is null && js is { MeasuredIterations: > 0, FailedIterations: 0 };
                sb.Append("<div style=\"margin:8px 0 2px\"><strong>").Append(H(j.Name)).Append("</strong> ").Append(Chip(ok ? "completed" : "failed", ok));
                if (js is { MeasuredIterations: > 0 })
                    sb.Append(" <span style=\"color:#57606a\">total ").Append(H(Fmt.Ms(StatOf(js.Total, stat)))).Append(", success ").Append(H(Fmt.Pct(js.SuccessRatePct))).Append("</span>");
                sb.Append("</div>");
                if (js?.Steps.Count > 0)
                {
                    sb.Append("<table style=\"").Append(Table).Append("\"><tr><th style=\"").Append(Th).Append("\">Step</th><th style=\"").Append(Th).Append("\">")
                      .Append(H(stat)).Append("</th><th style=\"").Append(Th).Append("\">p95</th><th style=\"").Append(Th).Append("\">Max</th></tr>");
                    foreach (var st in js.Steps)
                        sb.Append("<tr><td style=\"").Append(Td).Append("\">").Append(H(st.Name)).Append("</td><td style=\"").Append(TdN).Append("\">")
                          .Append(H(Fmt.Ms(StatOf(st.Duration, stat)))).Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Ms(st.Duration.P95)))
                          .Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Ms(st.Duration.Max))).Append("</td></tr>");
                    sb.Append("</table>");
                }
                var error = j.Error;
                if (error is null && j.Iterations.FirstOrDefault(i => !i.IsWarmup && !i.Success) is { } f)
                    error = $"Iteration {f.Index} failed at '{f.FailedStep}': {f.Error}";
                if (error is not null) sb.Append("<div style=\"color:#cf222e;font-size:12px;margin-bottom:8px\">").Append(H(Trim(error, 300))).Append("</div>");
            }
        }

        if (run.Api?.Endpoints.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">API load tests</h3><table style=\"").Append(Table).Append("\"><tr>");
            foreach (var h in new[] { "Endpoint", "Requests", "RPS", "Errors", "p95", "p99" }) sb.Append("<th style=\"").Append(Th).Append("\">").Append(h).Append("</th>");
            sb.Append("</tr>");
            foreach (var e in run.Api.Endpoints)
                sb.Append("<tr><td style=\"").Append(Td).Append("\">").Append(H(e.Name)).Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Int(e.TotalRequests)))
                  .Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Num(e.Rps, "0.0"))).Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Pct(e.ErrorRatePct)))
                  .Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Ms(e.Latency.P95))).Append("</td><td style=\"").Append(TdN).Append("\">").Append(H(Fmt.Ms(e.Latency.P99))).Append("</td></tr>");
            sb.Append("</table>");
        }

        var failed = a?.Thresholds.Where(t => !t.Passed).ToList() ?? [];
        if (failed.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">Failed thresholds</h3><ul style=\"margin-top:4px\">");
            foreach (var t in failed.Take(15))
                sb.Append("<li>").Append(H(t.Target)).Append(": ").Append(H(t.Metric)).Append(" (").Append(H(t.Statistic)).Append(") ")
                  .Append(H(Fmt.Num(t.Actual))).Append(" &gt; ").Append(H(Fmt.Num(t.Limit))).Append("</li>");
            if (failed.Count > 15) sb.Append("<li>… ").Append(failed.Count - 15).Append(" more</li>");
            sb.Append("</ul>");
        }

        if (a?.Findings.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">Top findings</h3><ul style=\"margin-top:4px\">");
            foreach (var f in a.Findings.Take(MaxFindings))
                sb.Append("<li><strong>").Append(H(f.Severity.ToString())).Append("</strong> · ").Append(H(f.Title)).Append("</li>");
            if (a.Findings.Count > MaxFindings) sb.Append("<li>… ").Append(a.Findings.Count - MaxFindings).Append(" more in the report</li>");
            sb.Append("</ul>");
        }

        if (run.Warnings.Count > 0)
        {
            sb.Append("<h3 style=\"margin:12px 0 4px\">Warnings</h3><ul style=\"margin-top:4px;color:#9a6700\">");
            foreach (var w in run.Warnings.Take(10)) sb.Append("<li>").Append(H(Trim(w, 300))).Append("</li>");
            sb.Append("</ul>");
        }

        sb.Append("<p style=\"color:#57606a;font-size:12px;margin-top:18px\">");
        if (attachments.Count > 0) sb.Append("Attached: ").Append(H(string.Join(", ", attachments))).Append(". Open report.html in a browser for charts and details.<br>");
        if (omitted?.Count > 0) sb.Append("Not attached (size limit): ").Append(H(string.Join(", ", omitted))).Append(".<br>");
        if (!string.IsNullOrWhiteSpace(reportLocation)) sb.Append("Full results: <code>").Append(H(reportLocation)).Append("</code><br>");
        sb.Append("Run ").Append(H(run.RunId)).Append(" · generated by PerfLens ").Append(H(run.Environment.ToolVersion)).Append("</p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void Row(StringBuilder sb, string key, string valueHtml) =>
        sb.Append("<tr><td style=\"").Append(Td).Append(";color:#57606a\">").Append(H(key)).Append("</td><td style=\"").Append(Td).Append("\">").Append(valueHtml).Append("</td></tr>");

    private static string Chip(string text, bool ok) =>
        $"<span style=\"padding:1px 7px;border-radius:10px;font-size:12px;background:{(ok ? "#dafbe1" : "#ffebe9")};color:{(ok ? "#1a7f37" : "#cf222e")}\">{H(text)}</span>";

    private static string FindingCounts(AnalysisResult a)
    {
        if (a.Findings.Count == 0) return "none";
        return string.Join(", ", a.Findings.GroupBy(f => f.Severity).OrderByDescending(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}"));
    }

    private static double StatOf(MetricStats? stats, string statistic)
    {
        if (stats is null || stats.Count == 0) return double.NaN;
        try { return Stats.Get(stats, statistic); }
        catch (ArgumentException) { return stats.P75; }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string H(string? s) => string.IsNullOrEmpty(s) ? "" : WebUtility.HtmlEncode(s);
}
