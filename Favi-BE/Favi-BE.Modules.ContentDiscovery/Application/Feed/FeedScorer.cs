using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

namespace Favi_BE.Modules.ContentDiscovery.Application.Feed;

public sealed class TasteFeedOptions
{
    public bool Enabled { get; set; }
    public int TasteCandidates { get; set; } = 200;
    public int SocialCandidates { get; set; } = 100;
    public int ExplorationCandidates { get; set; } = 50;
    public double TasteWeight { get; set; } = 0.6;
    public double RecencyWeight { get; set; } = 0.2;
    public double SocialWeight { get; set; } = 0.2;
    public double UcbCoefficient { get; set; } = 0.1;
    public double Lambda { get; set; } = 0.7;
    public int ExplorationSlots { get; set; } = 2;
    public int MinSlotsPerCluster { get; set; } = 1;
    public double RecentHours { get; set; } = 48;
    public int LowImpressions { get; set; } = 50;
    public bool EnableFriendAffinity { get; set; } = true;
    public bool EnableFriendActivityCandidates { get; set; } = true;
    public int FriendActivityCandidates { get; set; } = 50;
    public int FriendWindowDays { get; set; } = 30;
    public int FriendActivityHours { get; set; } = 72;
}

public sealed record FeedCandidate(Guid Id, DateTime CreatedAt, float[] Embedding,
    bool Social = false, bool Exploration = false, long Impressions = 0, double? SocialScore = null);
public sealed record ScoredCandidate(FeedCandidate Candidate, double Score, TasteCluster? Cluster);
public sealed record FeedReason(string Code, string Text, Guid? ClusterId = null, string? ClusterLabel = null);

public sealed class FeedScorer
{
    public IReadOnlyList<ScoredCandidate> Score(IEnumerable<FeedCandidate> candidates,
        IReadOnlyList<TasteCluster> clusters, long totalImpressions, DateTime now, TasteFeedOptions options)
    {
        var assigned = candidates.Select(p => (Candidate: p, Nearest: clusters
            .Select(c => (Cluster: c, Cos: Cosine(p.Embedding, c.Centroid)))
            .OrderByDescending(c => c.Cos).FirstOrDefault())).ToList();
        var maxima = assigned.Where(p => p.Nearest.Cluster is not null)
            .GroupBy(p => p.Nearest.Cluster!.Id).ToDictionary(g => g.Key, g => g.Max(p => p.Nearest.Cos));
        return assigned.Select(item =>
        {
            var p = item.Candidate;
            var nearest = item.Nearest;
            var taste = nearest.Cluster is not null && maxima[nearest.Cluster.Id] > 0
                ? Math.Clamp(nearest.Cos / maxima[nearest.Cluster.Id], 0, 1) : 0;
            var recency = Math.Exp(-Math.Max(0, (now - p.CreatedAt).TotalHours) / options.RecentHours);
            var ucb = Math.Sqrt(Math.Log(Math.Max(1, totalImpressions)) / (Math.Max(0, p.Impressions) + 1.0));
            var social = p.SocialScore.HasValue ? Math.Clamp(p.SocialScore.Value, 0, 1) : (p.Social ? 1.0 : 0.0);
            return new ScoredCandidate(p, options.TasteWeight * taste + options.RecencyWeight * recency
                + options.SocialWeight * social + options.UcbCoefficient * ucb, nearest.Cluster);
        }).OrderByDescending(p => p.Score).ThenBy(p => p.Candidate.Id).ToList();
    }

    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length == 0 || a.Length != b.Length) return 0;
        double dot = 0, aa = 0, bb = 0;
        for (var i = 0; i < a.Length; i++) { dot += (double)a[i] * b[i]; aa += (double)a[i] * a[i]; bb += (double)b[i] * b[i]; }
        return aa == 0 || bb == 0 ? 0 : Math.Clamp(dot / Math.Sqrt(aa * bb), -1, 1);
    }
}
