using PerfLens.Core.Results;
using PerfLens.Core.Statistics;

namespace PerfLens.Analysis;

/// <summary>Aggregates a journey's measured (non-warm-up, successful) iterations into a <see cref="JourneySummary"/>.</summary>
public static class JourneySummarizer
{
    public static List<JourneyIteration> Measured(JourneyResult journey) =>
        (journey.Iterations ?? []).Where(i => i is not null && !i.IsWarmup && i.Success).ToList();

    public static JourneySummary Summarize(JourneyResult journey)
    {
        var measured = Measured(journey);
        int attempted = (journey.Iterations ?? []).Count(i => i is not null && !i.IsWarmup);
        var summary = new JourneySummary
        {
            MeasuredIterations = measured.Count,
            FailedIterations = attempted - measured.Count,
            SuccessRatePct = attempted == 0 ? 0 : Math.Round(100.0 * measured.Count / attempted, 1),
            Total = Stats.Compute(measured.Select(i => i.TotalMs)),
            Start = Stats.Compute(measured.Select(i => i.StartMs)),
        };

        // Keep the configured step order: first appearance across iterations.
        var order = new List<string>();
        foreach (var step in measured.SelectMany(i => i.Steps ?? []))
            if (step is not null && !order.Contains(step.Name, StringComparer.OrdinalIgnoreCase)) order.Add(step.Name);

        foreach (var name in order)
        {
            var steps = measured
                .SelectMany(i => i.Steps ?? [])
                .Where(s => s is not null && s.Success && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (steps.Count == 0) continue;
            summary.Steps.Add(new JourneyStepSummary
            {
                Name = name,
                Duration = Stats.Compute(steps.Select(s => s.DurationMs)),
                AvgRequests = Math.Round(steps.Average(s => (double)s.Requests), 1),
                AvgTransferKb = Math.Round(steps.Average(s => s.TransferBytes / 1024.0), 1),
                ApiCalls = PageSummarizer.SummarizeApiCalls(steps.Select(s => new PageIteration { ApiCalls = s.ApiCalls ?? [] })),
            });
        }
        return summary;
    }

    /// <summary>Reads a statistic of a step's duration, null when the step has no successful sample.</summary>
    public static double? StepStat(JourneyResult journey, string step, string statistic) =>
        journey.Summary?.Steps.FirstOrDefault(s => string.Equals(s.Name, step, StringComparison.OrdinalIgnoreCase))?.Duration is { Count: > 0 } d
            ? StatReader.Get(d, statistic)
            : null;
}
