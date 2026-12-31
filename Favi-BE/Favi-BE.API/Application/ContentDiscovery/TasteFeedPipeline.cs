using System.Diagnostics;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts.ReadModels;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Microsoft.Extensions.Options;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class TasteFeedPipeline(ITasteProfileRepository profiles, TasteCandidateSource taste,
    SocialCandidateSource social, ExplorationCandidateSource exploration, CandidateFilter filter,
    FeedImpressions impressions,
    IOptionsMonitor<TasteFeedOptions> settings, ILogger<TasteFeedPipeline> logger)
{
    public bool Enabled => settings.CurrentValue.Enabled;

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)?> GetAsync(Guid userId,
        int page, int size, Func<Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)>> coldStart,
        Func<IReadOnlyList<Guid>, Task<IReadOnlyList<PostReadModel>>> hydrate, CancellationToken ct)
    {
        if (!Enabled) return null;
        var options = settings.CurrentValue;
        var profile = await profiles.ReadAsync(userId, ct);
        if (profile is null || profile.Clusters.Count == 0)
        {
            var cold = await coldStart();
            var posts = cold.Items.Select(p => p with { Reason = new("explore", "Bài mới đang tìm khán giả") }).ToList();
            await impressions.RecordAsync(posts.Select(p => p.Id), ct);
            return (posts, cold.TotalCount);
        }
        // Shared AppDbContext is scoped: database operations are deliberately sequential.
        var tasteIds = await taste.GetAsync(profile.Clusters.ToList(), options.TasteCandidates, ct);
        var socialScores = await social.GetWithScoresAsync(userId, options, ct);
        var exploreIds = (await exploration.GetAsync(userId, options, ct)).ToHashSet();
        var candidates = await filter.ApplyAsync(userId, tasteIds.Concat(socialScores.Keys).Concat(exploreIds), ct);
        var ids = candidates.Select(p => p.Id).ToArray();
        var embeddings = await taste.EmbeddingsAsync(ids, ct);
        var counts = await impressions.ReadAsync(ids, ct);
        var ready = candidates.Select(p => p with { Embedding = embeddings.GetValueOrDefault(p.Id) ?? [],
            Social = socialScores.ContainsKey(p.Id),
            SocialScore = socialScores.TryGetValue(p.Id, out var sScore) ? sScore : null,
            Exploration = exploreIds.Contains(p.Id), Impressions = counts.Counts[p.Id] }).ToList();
        var timer = Stopwatch.StartNew();
        var scored = new FeedScorer().Score(ready, profile.Clusters.ToList(), counts.Total, DateTime.UtcNow, options);
        var ranked = new MmrReranker().Rank(scored, options.Lambda, size, options.ExplorationSlots, options.MinSlotsPerCluster);
        timer.Stop();
        logger.LogInformation("taste_feed_scoring_ms {ElapsedMs}", timer.Elapsed.TotalMilliseconds);
        var skip = ((long)page - 1) * size;
        var selected = skip >= ranked.Count ? [] : ranked.Skip((int)skip).Take(size).ToList();
        var loaded = await hydrate(selected.Select(p => p.Candidate.Id).ToList());
        var map = loaded.ToDictionary(p => p.Id);
        var reasons = new ReasonBuilder();
        var items = selected.Where(p => map.ContainsKey(p.Candidate.Id))
            .Select(p => map[p.Candidate.Id] with { Reason = reasons.Build(p) }).ToList();
        await impressions.RecordAsync(items.Select(p => p.Id), ct);
        return (items, ranked.Count);
    }
}
