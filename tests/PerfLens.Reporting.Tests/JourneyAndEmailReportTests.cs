using PerfLens.Core.Results;

namespace PerfLens.Reporting.Tests;

public sealed class JourneyAndEmailReportTests
{
    private static RunResult WithJourney()
    {
        var run = Fixtures.Rich();
        var stats = new MetricStats { Count = 2, Min = 400, Max = 900, Mean = 650, Median = 650, P75 = 775, P90 = 850, P95 = 875, P99 = 895 };
        run.Journeys.Add(new JourneyResult
        {
            Name = "Create quote <script>",
            StartUrl = "https://shop.test/app/",
            Iterations =
            {
                new JourneyIteration { Index = 1, Success = true, TotalMs = 2000, Steps = { new JourneyStepTiming { Name = "Item lookup", DurationMs = 400, Success = true } } },
                new JourneyIteration { Index = 2, Success = false, FailedStep = "Save quote", Error = "Timeout 30000ms exceeded", TracePath = "traces/journey-create-quote-2.zip" },
            },
            Summary = new JourneySummary
            {
                MeasuredIterations = 1, FailedIterations = 1, SuccessRatePct = 50, Total = stats, Start = stats,
                Steps = { new JourneyStepSummary { Name = "Item lookup", Duration = stats, AvgRequests = 3 } },
            },
        });
        return run;
    }

    [Fact]
    public void Html_markdown_and_csv_include_journeys()
    {
        var run = WithJourney();

        var html = HtmlReportWriter.Render(run);
        Assert.Contains("id=\"journeys\"", html);
        Assert.Contains("href=\"#journeys\"", html);
        Assert.Contains("Item lookup", html);
        Assert.Contains("traces/journey-create-quote-2.zip", html);
        Assert.Contains("Create quote &lt;script&gt;", html);
        Assert.DoesNotContain("Create quote <script>", html);

        var md = MarkdownReportWriter.Render(run);
        Assert.Contains("## Journeys", md);
        Assert.Contains("| Item lookup |", md);
        Assert.Contains("failed at **Save quote**", md);

        var csv = CsvReportWriter.Journeys(run);
        Assert.Contains("Item lookup", csv);
        Assert.Contains("Save quote", csv);
    }

    [Fact]
    public void Runs_without_journeys_keep_the_old_report_shape()
    {
        var html = HtmlReportWriter.Render(Fixtures.Rich());
        Assert.DoesNotContain("id=\"journeys\"", html);
        Assert.DoesNotContain("## Journeys", MarkdownReportWriter.Render(Fixtures.Rich()));
    }

    [Fact]
    public void Email_subject_and_body_summarize_the_run_safely()
    {
        var run = WithJourney();
        run.Label = "build 42";

        var subject = EmailReportBuilder.Subject(run, "PerfLens Nightly");
        Assert.StartsWith("PerfLens Nightly " + (run.Analysis!.Passed ? "PASS" : "FAIL") + ":", subject);
        Assert.Contains("[build 42]", subject);

        var body = EmailReportBuilder.Html(run, "/tmp/out", ["report.html", "summary.md"], ["perflens-report.zip"]);
        Assert.Contains("Journeys", body);
        Assert.Contains("Item lookup", body);
        Assert.Contains("Create quote &lt;script&gt;", body);
        Assert.DoesNotContain("<script", body);
        Assert.DoesNotContain("<style", body);
        Assert.Contains("Attached: report.html, summary.md", body);
        Assert.Contains("Not attached (size limit): perflens-report.zip", body);
        Assert.Contains("Iteration 2 failed at &#39;Save quote&#39;", body);
    }

    [Fact]
    public void Email_body_without_analysis_does_not_throw()
    {
        var run = Fixtures.Minimal();
        run.Analysis = null;
        Assert.Contains("No analysis", EmailReportBuilder.Html(run, null, []));
        Assert.Contains("NO ANALYSIS", EmailReportBuilder.Subject(run));
    }
}
