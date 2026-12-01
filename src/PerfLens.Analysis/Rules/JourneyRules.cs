using System.Globalization;
using PerfLens.Core.Results;

namespace PerfLens.Analysis.Rules;

/// <summary>JOURNEY_UNAVAILABLE / JOURNEY_ITERATION_FAILURES: a journey never or only sometimes completed.</summary>
public sealed class JourneyFailuresRule : IFindingRule
{
    public IEnumerable<Finding> Evaluate(AnalysisContext ctx)
    {
        foreach (var journey in ctx.Journeys)
        {
            var failed = (journey.Iterations ?? []).Where(i => i is not null && !i.IsWarmup && !i.Success).ToList();
            var sample = failed.FirstOrDefault();
            var reason = journey.Error
                ?? (sample is null ? null : $"{(sample.FailedStep is null ? "" : $"step '{sample.FailedStep}': ")}{sample.Error}")
                ?? "no measured iteration succeeded";

            if (AnalysisContext.IsUnavailable(journey))
            {
                yield return new Finding
                {
                    RuleId = "JOURNEY_UNAVAILABLE", Severity = Severity.Critical, Category = FindingCategory.Reliability,
                    Target = journey.Name,
                    Title = $"Journey {journey.Name} never completed",
                    Detail = $"Reason: {reason}",
                    Recommendation = "Run with --headed and browser.traceOnFailure: true, then open the trace (npx playwright show-trace) to see which selector or condition did not appear.",
                };
            }
            else if (failed.Count > 0)
            {
                int total = failed.Count + (journey.Summary?.MeasuredIterations ?? 0);
                yield return new Finding
                {
                    RuleId = "JOURNEY_ITERATION_FAILURES", Severity = Severity.High, Category = FindingCategory.Reliability,
                    Target = journey.Name, Metric = "failed_iterations", Value = failed.Count,
                    Title = $"{failed.Count} of {total} iterations of journey {journey.Name} failed",
                    Detail = $"Step statistics use only successful iterations. First failure: {reason}",
                    Recommendation = "Intermittent journey failures usually mean slow or flaky back-end calls, or a selector that depends on timing; check the saved traces.",
                };
            }
        }
    }
}

/// <summary>JOURNEY_SLOW_STEP: a measured step's typical duration is above 1 s (Medium) or 3 s (High) and it has no maxMs.</summary>
public sealed class JourneySlowStepRule : IFindingRule
{
    public const double MediumMs = 1000;
    public const double HighMs = 3000;

    public IEnumerable<Finding> Evaluate(AnalysisContext ctx)
    {
        foreach (var journey in ctx.Journeys.Where(j => !AnalysisContext.IsUnavailable(j)))
        {
            var config = (ctx.Config.Journeys ?? []).FirstOrDefault(j => string.Equals(j.Name, journey.Name, StringComparison.OrdinalIgnoreCase));
            foreach (var step in journey.Summary?.Steps ?? [])
            {
                bool hasLimit = config?.Steps.Any(s => s.MaxMs is not null && string.Equals(s.Name, step.Name, StringComparison.OrdinalIgnoreCase)) == true;
                if (hasLimit || step.Duration.Count == 0) continue;
                double value = StatReader.Get(step.Duration, ctx.Statistic);
                if (value < MediumMs) continue;
                var slowest = step.ApiCalls.OrderByDescending(a => a.Duration.P95).FirstOrDefault();
                var api = slowest is null ? "" : $" Slowest call during the step: {slowest.Method} {AnalysisContext.ShortUrl(slowest.SampleUrl)} (p95 {slowest.Duration.P95.ToString("F0", CultureInfo.InvariantCulture)} ms).";
                yield return new Finding
                {
                    RuleId = "JOURNEY_SLOW_STEP", Severity = value >= HighMs ? Severity.High : Severity.Medium, Category = FindingCategory.Performance,
                    Target = $"{journey.Name} › {step.Name}", Metric = "step_ms", Value = Math.Round(value, 1),
                    Title = $"Step '{step.Name}' takes {value.ToString("F0", CultureInfo.InvariantCulture)} ms ({ctx.Statistic})",
                    Detail = $"Users wait about {(value / 1000).ToString("F1", CultureInfo.InvariantCulture)} s for this action in journey {journey.Name}; {step.AvgRequests.ToString("F1", CultureInfo.InvariantCulture)} requests per step on average.{api}",
                    Recommendation = "Look at the API calls made during the step: slow or sequential back-end calls dominate interaction time. Set maxMs on the step to gate it in CI.",
                };
            }
        }
    }
}
