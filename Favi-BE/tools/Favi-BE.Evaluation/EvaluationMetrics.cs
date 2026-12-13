namespace Favi_BE.Evaluation;

public static class EvaluationMetrics
{
    public static double PrecisionAt20(IEnumerable<bool> relevance) => relevance.Take(20).Count(x => x) / 20d;

    public static double NdcgAt20(IEnumerable<bool> relevance, int eligibleRelevant)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(eligibleRelevant);
        var ideal = Enumerable.Range(0, Math.Min(20, eligibleRelevant)).Sum(i => 1 / Math.Log2(i + 2));
        return ideal == 0 ? 0 : relevance.Take(20).Select((r, i) => r ? 1 / Math.Log2(i + 2) : 0).Sum() / ideal;
    }
}
