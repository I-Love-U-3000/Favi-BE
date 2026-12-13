namespace Favi_BE.Modules.ContentDiscovery.Application.Feed;

public sealed class MmrReranker
{
    public IReadOnlyList<ScoredCandidate> Rank(IReadOnlyList<ScoredCandidate> scored, double lambda,
        int pageSize, int explorationSlots, int minSlotsPerCluster = 1, int maxPages = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPages);
        var remaining = scored.ToList();
        var selected = new List<ScoredCandidate>();
        var redundancy = remaining.ToDictionary(p => p.Candidate.Id, _ => double.NegativeInfinity);
        while (remaining.Count > 0 && (long)selected.Count < (long)pageSize * maxPages)
        {
            var size = Math.Min(pageSize, remaining.Count);
            var explore = Math.Min(Math.Clamp(explorationSlots, 0, size), remaining.Count(p => p.Candidate.Exploration));
            // Unconstrained MMR determines the social posts that earn places naturally.
            var natural = SelectPage(new Dictionary<Guid, double>(redundancy), null, null);
            var social = natural.Where(p => p.Candidate.Social && !p.Candidate.Exploration)
                .Select(p => p.Candidate.Id).ToHashSet();
            var groups = remaining.Where(IsTaste).GroupBy(p => p.Cluster!.Id)
                .OrderByDescending(g => g.First().Cluster!.Weight).ToList();
            var slots = Math.Min(size - explore - social.Count, groups.Sum(g => g.Count()));
            var quotas = groups.ToDictionary(g => g.Key, _ => 0);
            // On undersized pages, minimums go to heavier clusters first.
            for (var round = 0; round < Math.Max(0, minSlotsPerCluster) && slots > 0; round++)
                foreach (var group in groups.Where(g => quotas[g.Key] < g.Count()))
                {
                    quotas[group.Key]++;
                    if (--slots == 0) break;
                }
            while (slots > 0)
            {
                var available = groups.Where(g => quotas[g.Key] < g.Count()).ToList();
                if (available.Count == 0) break;
                var weight = available.Sum(g => g.First().Cluster!.Weight);
                var budget = slots + available.Sum(g => quotas[g.Key]);
                var next = available.OrderByDescending(g => budget * (weight > 0
                    ? g.First().Cluster!.Weight / weight : 1d / available.Count) - quotas[g.Key]).First();
                quotas[next.Key]++;
                slots--;
            }
            var page = SelectPage(redundancy, quotas, social);
            selected.AddRange(page);
            var ids = page.Select(p => p.Candidate.Id).ToHashSet();
            remaining.RemoveAll(p => ids.Contains(p.Candidate.Id));

            List<ScoredCandidate> SelectPage(Dictionary<Guid, double> similarities,
                Dictionary<Guid, int>? quotas, HashSet<Guid>? social)
            {
                var pool = remaining.ToList();
                var page = new List<ScoredCandidate>();
                while (page.Count < size)
                {
                    var needed = explore - page.Count(p => p.Candidate.Exploration);
                    var reserve = size - page.Count <= needed;
                    var reserveSocial = social is not null && size - page.Count <= needed +
                        pool.Count(p => p.Candidate.Social && !p.Candidate.Exploration && social.Contains(p.Candidate.Id));
                    var eligible = pool.Where(p => p.Candidate.Exploration ? needed > 0
                        : !reserve && (quotas is null || (p.Candidate.Social ? social!.Contains(p.Candidate.Id)
                            : !reserveSocial && (p.Cluster is null || quotas.GetValueOrDefault(p.Cluster.Id) > 0)))).ToList();
                    // Exhausted pools must not leave holes in a page.
                    if (eligible.Count == 0) eligible = pool.Where(p => !reserve || p.Candidate.Exploration).ToList();
                    var next = eligible.OrderByDescending(p => lambda * p.Score - (1 - lambda) *
                        (selected.Count + page.Count == 0 ? 0 : similarities[p.Candidate.Id])).First();
                    page.Add(next);
                    pool.Remove(next);
                    if (quotas is not null && IsTaste(next)) quotas[next.Cluster!.Id]--;
                    foreach (var candidate in pool)
                        similarities[candidate.Candidate.Id] = Math.Max(similarities[candidate.Candidate.Id],
                            FeedScorer.Cosine(candidate.Candidate.Embedding, next.Candidate.Embedding));
                }
                return page;
            }
        }
        return selected;
    }

    private static bool IsTaste(ScoredCandidate p) => !p.Candidate.Exploration && !p.Candidate.Social && p.Cluster is not null;
}
