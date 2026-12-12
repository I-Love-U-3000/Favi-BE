namespace Favi_BE.Modules.ContentDiscovery.Application.Feed;

public sealed class ReasonBuilder
{
    public FeedReason Build(ScoredCandidate candidate) => candidate.Candidate.Exploration
        ? new("explore", "Bài mới đang tìm khán giả")
        : candidate.Candidate.Social ? new("social", "Từ người bạn theo dõi")
        : candidate.Cluster is { } cluster
            ? new("taste", string.IsNullOrWhiteSpace(cluster.Label) ? "Giống gu của bạn"
                : $"Giống gu '{cluster.Label}' của bạn", cluster.Id, cluster.Label)
            : new("new", "Bài mới dành cho bạn");
}
