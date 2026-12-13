namespace Favi_BE.Evaluation;

public static class EvaluationMetrics
{
    public static string[] OnboardingTopics(IEnumerable<string[]> imageTags) => imageTags
        .SelectMany(tags => tags.Distinct(StringComparer.Ordinal))
        .GroupBy(tag => tag, StringComparer.Ordinal).OrderByDescending(g => g.Count())
        .ThenBy(g => g.Key, StringComparer.Ordinal).Take(3).Select(g => g.Key).ToArray();

    public static double Fresh48hAt20(IEnumerable<DateTime> createdAt, DateTime clock) =>
        createdAt.Take(20).Count(date => date > clock.AddHours(-48)) / 20d;

    public static double LowExposureAt20(IEnumerable<long> priorImpressions) =>
        priorImpressions.Take(20).Count(count => count < 50) / 20d;

    public static double PrecisionAt20(IEnumerable<bool> relevance) => relevance.Take(20).Count(x => x) / 20d;

    public static double NdcgAt20(IEnumerable<bool> relevance, int eligibleRelevant)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(eligibleRelevant);
        var ideal = Enumerable.Range(0, Math.Min(20, eligibleRelevant)).Sum(i => 1 / Math.Log2(i + 2));
        return ideal == 0 ? 0 : relevance.Take(20).Select((r, i) => r ? 1 / Math.Log2(i + 2) : 0).Sum() / ideal;
    }
}
