using System.Text;
using PerfLens.Core.Results;
using PerfLens.Core.Statistics;
using PerfLens.Reporting.Internal;

namespace PerfLens.Reporting;

public sealed partial class HtmlReportWriter
{
    private static void AppendJourneys(StringBuilder sb, RenderContext ctx)
    {
        SectionStart(sb, "journeys", "User journeys",
            $"Scripted flows. Each measured step is timed from the action until its ready condition held ({H(ctx.StatLabel)} shown, plus p95 and max).");
        foreach (var journey in ctx.Run.Journeys)
        {
            var summary = journey.Summary;
            var ok = journey.Error is null && summary is { MeasuredIterations: > 0, FailedIterations: 0 };
            var partial = journey.Error is null && summary is { MeasuredIterations: > 0, FailedIterations: > 0 };
            sb.Append("<article class=\"card\"><h3>").Append(H(journey.Name)).Append(" <span class=\"chip ")
              .Append(ok ? "ok" : partial ? "warn" : "bad").Append("\">")
              .Append(ok ? "completed" : partial ? $"{summary!.FailedIterations} failed" : "failed").Append("</span></h3>\n");
            if (!string.IsNullOrWhiteSpace(journey.Description)) sb.Append("<p class=\"muted\">").Append(H(journey.Description)).Append("</p>\n");
            sb.Append("<p>Start: ").Append(Link(journey.StartUrl, 100));
            if (summary is { MeasuredIterations: > 0 })
            {
                sb.Append(" · ").Append(summary.MeasuredIterations).Append(" successful iteration(s), success rate ").Append(Fmt.Pct(summary.SuccessRatePct))
                  .Append(" · total ").Append(Fmt.Ms(Stat(summary.Total, ctx.Statistic))).Append(" · start page ready ").Append(Fmt.Ms(Stat(summary.Start, ctx.Statistic)));
            }
            sb.Append("</p>\n");
            if (journey.Error is not null) sb.Append("<p class=\"error\">").Append(H(journey.Error)).Append("</p>\n");

            if (summary?.Steps.Count > 0)
            {
                sb.Append("<div class=\"table-wrap\"><table class=\"data\"><thead><tr><th>Step</th><th class=\"n\">")
                  .Append(H(ctx.StatLabel)).Append("</th><th class=\"n\">p95</th><th class=\"n\">Max</th><th class=\"n\">Samples</th><th class=\"n\">Requests</th><th class=\"n\">KB</th><th>Slowest API call</th></tr></thead><tbody>");
                foreach (var step in summary.Steps)
                {
                    var slowest = step.ApiCalls.OrderByDescending(a => a.Duration.P95).FirstOrDefault();
                    sb.Append("<tr><td>").Append(H(step.Name)).Append("</td><td class=\"n\"><strong>").Append(Fmt.Ms(Stat(step.Duration, ctx.Statistic)))
                      .Append("</strong></td><td class=\"n\">").Append(Fmt.Ms(step.Duration.P95)).Append("</td><td class=\"n\">").Append(Fmt.Ms(step.Duration.Max))
                      .Append("</td><td class=\"n\">").Append(step.Duration.Count).Append("</td><td class=\"n\">").Append(Fmt.Num(step.AvgRequests, "0.#"))
                      .Append("</td><td class=\"n\">").Append(Fmt.Num(step.AvgTransferKb, "0.#")).Append("</td><td class=\"url\">");
                    if (slowest is null) sb.Append("<span class=\"muted\">none</span>");
                    else sb.Append("<span class=\"method\">").Append(H(slowest.Method)).Append("</span> <span title=\"").Append(H(slowest.SampleUrl)).Append("\">")
                        .Append(H(Truncate(slowest.NormalizedUrl, 70))).Append("</span> ").Append(Fmt.Ms(slowest.Duration.P95)).Append(" p95");
                    sb.Append("</td></tr>");
                }
                sb.Append("</tbody></table></div>\n");
            }

            var failures = journey.Iterations.Where(i => !i.IsWarmup && !i.Success).ToList();
            if (failures.Count > 0)
            {
                sb.Append("<h4>Failed iterations</h4><ul class=\"error-list\">");
                foreach (var f in failures)
                {
                    sb.Append("<li><span class=\"chip bad\">#").Append(f.Index).Append("</span> step <strong>").Append(H(f.FailedStep)).Append("</strong>: <code>")
                      .Append(H(Truncate(f.Error ?? "unknown error", 400))).Append("</code>");
                    if (f.TracePath is not null) sb.Append(" <span class=\"muted\">trace: ").Append(H(f.TracePath)).Append("</span>");
                    sb.Append("</li>");
                }
                sb.Append("</ul>\n");
            }
            if (journey.ScreenshotPath is not null)
                sb.Append("<p class=\"muted\">End-state screenshot: <code>").Append(H(journey.ScreenshotPath)).Append("</code></p>\n");
            sb.Append("</article>\n");
        }
        SectionEnd(sb);
    }

    private static double Stat(MetricStats? stats, string statistic)
    {
        if (stats is null || stats.Count == 0) return double.NaN;
        try { return Stats.Get(stats, statistic); }
        catch (ArgumentException) { return stats.P75; }
    }
}
