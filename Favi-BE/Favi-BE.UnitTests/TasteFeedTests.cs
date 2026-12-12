using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

namespace Favi_BE.UnitTests;

public class TasteFeedTests
{
    private static float[] Vector(int axis)
    {
        var v = new float[512]; v[axis] = 1; return v;
    }
    private static ScoredCandidate Candidate(double score, int axis = 0, bool explore = false)
        => new(new(Guid.NewGuid(), DateTime.UtcNow, Vector(axis), Exploration: explore), score, null);

    [Fact]
    public void UcbHandlesZeroCountsAndUsesConfiguredWeights()
    {
        var options = new TasteFeedOptions { TasteWeight = 0, RecencyWeight = 0, SocialWeight = 0, UcbCoefficient = 0.1 };
        var candidate = new FeedCandidate(Guid.NewGuid(), DateTime.UtcNow, Vector(0));
        var scorer = new FeedScorer();
        Assert.Equal(0, scorer.Score([candidate], [], 0, candidate.CreatedAt, options)[0].Score);
        Assert.Equal(0.1 * Math.Sqrt(Math.Log(100)), scorer.Score([candidate], [], 100, candidate.CreatedAt, options)[0].Score, 10);
        Assert.True(scorer.Score([candidate with { Impressions = 9 }], [], 100, candidate.CreatedAt, options)[0].Score <
                    scorer.Score([candidate], [], 100, candidate.CreatedAt, options)[0].Score);
        options.UcbCoefficient = 0; options.RecencyWeight = 0.2; options.SocialWeight = 0.2; options.TasteWeight = 0.6;
        var profile = TasteProfile.CreateFromOnboarding(Guid.NewGuid(), Enumerable.Range(0, 6).Select(_ => Vector(0)).ToArray(), Enumerable.Range(0, 8).Select(Vector).ToArray());
        Assert.Equal(1, scorer.Score([candidate with { Social = true }], profile.Clusters.ToList(), 0, candidate.CreatedAt, options)[0].Score, 6);
    }

    [Fact]
    public void LambdaOnePreservesScoreOrderAndSmallLambdaDiversifies()
    {
        var candidates = new[] { Candidate(1), Candidate(0.99), Candidate(0.98, 1) };
        var ranker = new MmrReranker();
        Assert.Equal(candidates, ranker.Rank(candidates, 1, 20, 0));
        Assert.Equal(candidates[2], ranker.Rank(candidates, 0.1, 20, 0)[1]);
    }

    [Fact]
    public void EveryFullPageReservesTwoExplorationSlotsWithoutDuplicates()
    {
        var candidates = Enumerable.Range(0, 40).Select(i => Candidate(100 - i)).Concat(
            Enumerable.Range(0, 4).Select(i => Candidate(-i, 1, true))).ToList();
        var ranked = new MmrReranker().Rank(candidates, 0.7, 20, 2);
        Assert.Equal(2, ranked.Take(20).Count(p => p.Candidate.Exploration));
        Assert.Equal(2, ranked.Skip(20).Take(20).Count(p => p.Candidate.Exploration));
        Assert.Equal(candidates.Count, ranked.Select(p => p.Candidate.Id).Distinct().Count());
    }

    [Fact]
    public void InsufficientExplorationStillReturnsAvailablePosts()
    {
        var candidates = new[] { Candidate(1), Candidate(0, 1, true) };
        Assert.Equal(2, new MmrReranker().Rank(candidates, 0.7, 20, 2).Count);
        Assert.Equal("explore", new ReasonBuilder().Build(candidates[1]).Code);
    }
}
