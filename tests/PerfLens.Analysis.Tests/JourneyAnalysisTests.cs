using PerfLens.Core.Configuration;
using PerfLens.Core.Results;

namespace PerfLens.Analysis.Tests;

public sealed class JourneyAnalysisTests
{
    private static JourneyIteration Iteration(int index, bool success, params (string Name, double Ms)[] steps) => new()
    {
        Index = index,
        Success = success,
        StartMs = 800,
        TotalMs = 800 + steps.Sum(s => s.Ms),
        FailedStep = success ? null : "Save quote",
        Error = success ? null : "Timeout 30000ms exceeded",
        Steps = steps.Select(s => new JourneyStepTiming
        {
            Name = s.Name, DurationMs = s.Ms, Success = true, Requests = 3,
            ApiCalls = { new ApiCall { Method = "GET", Url = "https://app.test/api/parts/1", NormalizedUrl = "https://app.test/api/parts/{id}", Status = 200, DurationMs = s.Ms - 50 } },
        }).ToList(),
    };

    private static (RunResult Run, PerfLensConfig Config) Build(params JourneyIteration[] iterations)
    {
        var run = new RunResult { BaseUrl = "https://app.test" };
        run.Journeys.Add(new JourneyResult { Name = "Quote", Iterations = iterations.ToList() });
        var config = new PerfLensConfig { Target = { BaseUrl = "https://app.test" } };
        config.Journeys.Add(new JourneyConfig
        {
            Name = "Quote",
            Steps =
            {
                new JourneyStep { Name = "Item lookup", Measure = true, Action = LoginAction.Click, Selector = "#a", MaxMs = 1000 },
                new JourneyStep { Name = "Save quote", Measure = true, Action = LoginAction.Click, Selector = "#b" },
            },
        });
        return (run, config);
    }

    [Fact]
    public void Summarizes_steps_in_order_and_success_rate()
    {
        var (run, config) = Build(
            Iteration(1, true, ("Item lookup", 600), ("Save quote", 1500)),
            Iteration(2, true, ("Item lookup", 800), ("Save quote", 1700)),
            Iteration(3, false, ("Item lookup", 700)),
            new JourneyIteration { Index = 0, IsWarmup = true, Success = true, Steps = { new JourneyStepTiming { Name = "Item lookup", DurationMs = 9999, Success = true } } });

        var analysis = new AnalysisEngine().Analyze(run, config, null);

        var s = run.Journeys[0].Summary!;
        Assert.Equal(2, s.MeasuredIterations);
        Assert.Equal(1, s.FailedIterations);
        Assert.Equal(66.7, s.SuccessRatePct);
        Assert.Equal(["Item lookup", "Save quote"], s.Steps.Select(x => x.Name));
        Assert.Equal(800, s.Steps[0].Duration.Max);
        Assert.Single(s.Steps[0].ApiCalls);

        var availability = Assert.Single(analysis.Thresholds, t => t.Scope == "journey" && t.Metric == ThresholdEvaluator.Availability);
        Assert.False(availability.Passed);
        var stepLimit = Assert.Single(analysis.Thresholds, t => t.Metric == "step_ms");
        Assert.Equal("Quote › Item lookup", stepLimit.Target);
        Assert.True(stepLimit.Passed);
        Assert.False(analysis.Passed);

        Assert.Contains(analysis.Findings, f => f.RuleId == "JOURNEY_ITERATION_FAILURES" && f.Detail.Contains("Save quote"));
        var slow = Assert.Single(analysis.Findings, f => f.RuleId == "JOURNEY_SLOW_STEP");
        Assert.Equal("Quote › Save quote", slow.Target);
        Assert.Equal(Severity.Medium, slow.Severity);
    }

    [Fact]
    public void Journey_without_successful_iteration_is_unavailable_and_critical()
    {
        var (run, config) = Build(Iteration(1, false));
        var analysis = new AnalysisEngine().Analyze(run, config, null);

        Assert.Contains(analysis.Findings, f => f.RuleId == "JOURNEY_UNAVAILABLE" && f.Severity == Severity.Critical);
        Assert.Contains(analysis.Thresholds, t => t.Scope == "journey" && !t.Passed);
        Assert.DoesNotContain(analysis.Thresholds, t => t.Metric == "step_ms");
    }

    [Fact]
    public void Journeys_do_not_change_the_page_score_but_step_regressions_are_reported()
    {
        var (baseline, config) = Build(Iteration(1, true, ("Item lookup", 500), ("Save quote", 1000)));
        var (current, _) = Build(Iteration(1, true, ("Item lookup", 900), ("Save quote", 1000)));

        var analysis = new AnalysisEngine().Analyze(current, config, baseline);

        Assert.Equal(0, analysis.Score);
        var regression = Assert.Single(analysis.Regressions, r => r.Scope == "journey" && r.Metric == "step_ms" && r.Regressed);
        Assert.Equal("Quote › Item lookup", regression.Target);
        Assert.Contains(analysis.Regressions, r => r.Scope == "journey" && r.Metric == "total_ms");
    }

    [Fact]
    public void Ready_threshold_uses_wall_clock()
    {
        var run = new RunBuilder().Page("Dashboard", p => p.Iterations(3, i => i.WallClockMs = 6000)).Build();
        var config = new PerfLensConfig { Target = { BaseUrl = RunBuilder.Base } };
        config.Thresholds.Page.ReadyMs = 5000;

        var analysis = new AnalysisEngine().Analyze(run, config, null);

        var ready = Assert.Single(analysis.Thresholds, t => t.Metric == MetricNames.WallClock);
        Assert.False(ready.Passed);
        Assert.Equal(6000, ready.Actual);
    }
}
