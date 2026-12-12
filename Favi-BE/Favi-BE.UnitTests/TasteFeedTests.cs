using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

namespace Favi_BE.UnitTests;

public class TasteFeedTests
{
    [Theory]
    [InlineData(30, 30, 30, 8, 5, 5)]
    [InlineData(30, 30, 0, 11, 7, 0)]
    [InlineData(2, 30, 30, 2, 8, 8)]
    public void ClusterQuotasUseWeightsAndRedistributeExhaustedCandidates(int a, int b, int c, int qa, int qb, int qc)
    {
        var profile = TasteProfile.CreateFromOnboarding(Guid.NewGuid(),
            new[] { 0, 0, 0, 1, 1, 2, 2 }.Select(Vector).ToArray(), Enumerable.Range(0, 8).Select(Vector).ToArray());
        var clusters = profile.Clusters.ToArray();
        var candidates = new[] { a, b, c }.SelectMany((count, i) => Enumerable.Range(0, count)
            .Select(_ => Candidate(1 - i * 0.1, i) with { Cluster = clusters[i] }))
            .Concat(Enumerable.Range(0, 4).Select(_ => Candidate(0, 3, true))).ToList();
        var ranked = new MmrReranker().Rank(candidates, 0.7, 20, 2);
        var page = ranked.Take(20).ToList();
        Assert.Equal(2, page.Count(p => p.Candidate.Exploration));
        Assert.Equal(new[] { qa, qb, qc }, clusters.Select(cluster => page.Count(p => p.Cluster?.Id == cluster.Id)));
        if (a == 30 && b == 30 && c == 30)
            Assert.Equal(new[] { 8, 5, 5 }, clusters.Select(cluster => ranked.Skip(20).Take(20).Count(p => p.Cluster?.Id == cluster.Id)));
        Assert.Equal(candidates.Count, ranked.Select(p => p.Candidate.Id).Distinct().Count());
    }

    [Fact]
    public void TasteNormalizationUsesClusterMaximumAndHandlesNonpositiveCosines()
    {
        var profile = TasteProfile.CreateWithCluster(Guid.NewGuid(), "keyword", Vector(0), "text");
        var low = Vector(1); low[0] = 0.3f;
        var negative = Vector(0); negative[0] = -1;
        var now = DateTime.UtcNow;
        var candidates = new[] { Vector(0), low, negative, Array.Empty<float>() }
            .Select(v => new FeedCandidate(Guid.NewGuid(), now, v)).ToList();
        var options = new TasteFeedOptions { TasteWeight = 1, RecencyWeight = 0, SocialWeight = 0, UcbCoefficient = 0 };
        var scorer = new FeedScorer();
        var scores = scorer.Score(candidates, profile.Clusters.ToList(), 0, now, options);
        Assert.Equal(FeedScorer.Cosine(low, Vector(0)), scores.Single(p => p.Candidate.Embedding == low).Score, 8);
        Assert.All(scores.Where(p => p.Candidate.Embedding == negative || p.Candidate.Embedding.Length == 0), p => Assert.Equal(0, p.Score));
        Assert.Equal(0, scorer.Score([candidates[2]], profile.Clusters.ToList(), 0, now, options)[0].Score);
    }

    [Fact]
    public void RawCosineAssignsClustersAndLowTextCosineNormalizesWithinCluster()
    {
        var profile = TasteProfile.CreateFromOnboarding(Guid.NewGuid(),
            new[] { 0, 0, 0, 0, 0, 1 }.Select(Vector).ToArray(), Enumerable.Range(0, 8).Select(Vector).ToArray());
        var text = profile.Clusters.Last();
        var low = Vector(2); low[0] = 0.2f; low[1] = 0.3f;
        var candidates = Enumerable.Range(0, 30).Select(_ => new FeedCandidate(Guid.NewGuid(), DateTime.UtcNow, Vector(0)))
            .Concat(Enumerable.Range(0, 30).Select(_ => new FeedCandidate(Guid.NewGuid(), DateTime.UtcNow, low))).ToList();
        var scored = new FeedScorer().Score(candidates, profile.Clusters.ToList(), 0, DateTime.UtcNow,
            new TasteFeedOptions { TasteWeight = 1, RecencyWeight = 0, SocialWeight = 0, UcbCoefficient = 0 });
        Assert.All(scored, p => Assert.Equal(1, p.Score, 8));
        Assert.All(scored.Where(p => p.Candidate.Embedding == low), p => Assert.Equal(text.Id, p.Cluster!.Id));
        Assert.Contains(new MmrReranker().Rank(scored, 0.7, 20, 2).Take(20), p => p.Cluster!.Id == text.Id);
        Assert.Equal(text.Id, new ReasonBuilder().Build(scored.First(p => p.Candidate.Embedding == low)).ClusterId);
    }

    [Fact]
    public void NaturalSocialSlotsDoNotConsumeClusterQuotas()
    {
        var profile = TasteProfile.CreateFromOnboarding(Guid.NewGuid(),
            new[] { 0, 0, 0, 1, 1, 1 }.Select(Vector).ToArray(), Enumerable.Range(0, 8).Select(Vector).ToArray());
        var clusters = profile.Clusters.ToArray();
        var candidates = clusters.SelectMany((c, i) => Enumerable.Range(0, 30)
            .Select(_ => Candidate(1, i) with { Cluster = c }))
            .Concat(Enumerable.Range(0, 4).Select(_ => Candidate(10) with { Candidate = new(Guid.NewGuid(), DateTime.UtcNow, Vector(0), Social: true), Cluster = clusters[0] }))
            .Concat(Enumerable.Range(0, 2).Select(_ => Candidate(0, 2, true))).ToList();
        var page = new MmrReranker().Rank(candidates, 1, 20, 2).Take(20).ToList();
        Assert.Equal(4, page.Count(p => p.Candidate.Social));
        Assert.Equal(2, page.Count(p => p.Candidate.Exploration));
        Assert.All(clusters, c => Assert.Equal(7, page.Count(p => !p.Candidate.Social && p.Cluster?.Id == c.Id)));
    }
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
