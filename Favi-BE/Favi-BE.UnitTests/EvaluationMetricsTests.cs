using Favi_BE.Evaluation;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;

namespace Favi_BE.UnitTests;

public class EvaluationMetricsTests
{
    [Fact]
    public void TopicsUseImageFrequencyWithOrdinalTiesAndAtMostThreeTags()
    {
        Assert.Equal(new[] { "b", "a", "c" }, EvaluationMetrics.OnboardingTopics(
            [["b", "b", "a"], ["b", "c"], ["b", "d"], ["a"], ["c"], ["d"]]));
        Assert.Empty(EvaluationMetrics.OnboardingTopics([]));
        Assert.Equal(new[] { "only" }, EvaluationMetrics.OnboardingTopics([["only"]]));
    }

    [Fact]
    public void FreshnessAndExposureAreSeparateStrictThresholdsBeforeDisplay()
    {
        var clock = DateTime.UnixEpoch.AddDays(3);
        Assert.Equal(.05, EvaluationMetrics.Fresh48hAt20([clock.AddHours(-48), clock.AddHours(-47)], clock));
        Assert.Equal(.1, EvaluationMetrics.LowExposureAt20([0, 49, 50, 51]));
        Assert.Equal(0, EvaluationMetrics.Fresh48hAt20(Enumerable.Repeat(clock.AddDays(-3), 20).Append(clock), clock));
        Assert.Equal(0, EvaluationMetrics.LowExposureAt20(Enumerable.Repeat(50L, 20).Append(0)));
        // The 50th display is low exposure; the next user/session sees the accumulated count.
        long count = 49;
        Assert.Equal(.05, EvaluationMetrics.LowExposureAt20([count++]));
        Assert.Equal(0, EvaluationMetrics.LowExposureAt20([count]));
    }

    [Fact]
    public void PrecisionUsesTwentyEvenOnShortPagesAndIgnoresRankTwentyOne()
    {
        Assert.Equal(.1, EvaluationMetrics.PrecisionAt20([true, false, true]));
        Assert.Equal(0, EvaluationMetrics.PrecisionAt20(Enumerable.Repeat(false, 20).Append(true)));
        Assert.Equal(0, EvaluationMetrics.PrecisionAt20([]));
    }

    [Fact]
    public void NdcgMatchesHandComputedBinaryExample()
    {
        // Relevant at ranks 1 and 3; ideal ranks 1 and 2.
        Assert.Equal((1 + .5) / (1 + 1 / Math.Log2(3)), EvaluationMetrics.NdcgAt20([true, false, true], 2), 12);
        Assert.Equal(1, EvaluationMetrics.NdcgAt20([true], 1));
        Assert.Equal(0, EvaluationMetrics.NdcgAt20([false], 0));
        Assert.Equal(0, EvaluationMetrics.NdcgAt20([], 3));
    }

    [Fact]
    public void BoundedMmrHasExactlyTheProductionFirstPage()
    {
        var rows = Enumerable.Range(0, 45).Select(i => {
            var v = new float[512]; v[i % 3] = 1;
            return new ScoredCandidate(new FeedCandidate(new Guid(i + 1, 0, 0, new byte[8]), DateTime.UnixEpoch, v,
                Exploration: i % 7 == 0), 1 - i / 100d, null);
        }).ToList();
        var reranker = new MmrReranker();
        Assert.Equal(reranker.Rank(rows, .7, 20, 2).Take(20), reranker.Rank(rows, .7, 20, 2, maxPages: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => reranker.Rank(rows, .7, 20, 2, maxPages: 0));
    }
}
